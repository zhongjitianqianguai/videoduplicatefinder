// /*
//     Copyright (C) 2026 0x90d
//     This file is part of VideoDuplicateFinder
//     VideoDuplicateFinder is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published by
//     the Free Software Foundation, either version 3 of the License, or
//     (at your option) any later version.
//     VideoDuplicateFinder is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU Affero General Public License for more details.
//     You should have received a copy of the GNU Affero General Public License
//     along with VideoDuplicateFinder.  If not, see <http://www.gnu.org/licenses/>.
// */
//

using VDF.Core;
using VDF.Web.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorComponents()
	.AddInteractiveServerComponents();

builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<AuthService>();
builder.Services.AddSingleton<WebSettingsService>();
// ScanService is a singleton — one scan at a time, shared across all connections.
builder.Services.AddSingleton<ScanService>();
builder.Services.AddSingleton<FFmpegSetupService>();

var app = builder.Build();

// Route unhandled exceptions from ScanEngine's async void methods (post-await) to ScanService
// so they appear in the UI instead of crashing the process silently.
var scanService = app.Services.GetRequiredService<ScanService>();

AppDomain.CurrentDomain.UnhandledException += (_, e) => {
	var ex = e.ExceptionObject as Exception
		?? new Exception(e.ExceptionObject?.ToString() ?? "Unknown error");
	app.Logger.LogError(ex, "Unhandled exception in background thread");
	scanService.SetError(ex);
};

TaskScheduler.UnobservedTaskException += (_, e) => {
	app.Logger.LogError(e.Exception, "Unobserved task exception");
	scanService.SetError(e.Exception);
	e.SetObserved();
};

if (!app.Environment.IsDevelopment()) {
	app.UseExceptionHandler("/Error");
}

app.UseStaticFiles();
app.UseAntiforgery();

// Authentication gate — redirect unauthenticated requests to /login
var authService = app.Services.GetRequiredService<AuthService>();
app.Use(async (ctx, next) => {
	var path = ctx.Request.Path.Value ?? "/";
	// Always allow: login page, static files, Blazor framework resources
	if (!authService.AuthEnabled
		|| path.StartsWith("/login", StringComparison.OrdinalIgnoreCase)
		|| path.StartsWith("/auth/", StringComparison.OrdinalIgnoreCase)
		|| path.StartsWith("/_framework", StringComparison.OrdinalIgnoreCase)
		|| path.StartsWith("/_blazor", StringComparison.OrdinalIgnoreCase)
		|| path.StartsWith("/app.css", StringComparison.OrdinalIgnoreCase)
		|| path.StartsWith("/app.js", StringComparison.OrdinalIgnoreCase)) {
		await next();
		return;
	}
	if (!authService.IsAuthenticated(ctx)) {
		var returnUrl = Uri.EscapeDataString(path);
		ctx.Response.Redirect($"/login?returnUrl={returnUrl}");
		return;
	}
	await next();
});

// Login form POST handler — sets the auth cookie (can't do this from Blazor Server interactive mode)
app.MapPost("/auth/login", async (HttpContext ctx, AuthService auth) => {
	var form = await ctx.Request.ReadFormAsync();
	var password = form["password"].ToString();
	var returnUrl = form["returnUrl"].ToString();
	bool remember = form["remember"] == "true";

	if (auth.ValidatePassword(password)) {
		var token = auth.IssueToken();
		auth.SetAuthCookie(ctx, token, remember);
		ctx.Response.Redirect(string.IsNullOrEmpty(returnUrl) ? "/" : returnUrl);
	}
	else {
		var qs = "?error=1";
		if (!string.IsNullOrEmpty(returnUrl))
			qs += $"&returnUrl={Uri.EscapeDataString(returnUrl)}";
		ctx.Response.Redirect($"/login{qs}");
	}
});

// HQ thumbnail endpoint — extracts a fresh frame using configurable resolution and quality.
// Used by the card-based results view for crisp thumbnails.
var webSettings = app.Services.GetRequiredService<WebSettingsService>();
app.MapGet("/thumbnail/hq", async (HttpContext ctx, ScanService scan) => {
	string? path = ctx.Request.Query["path"];
	if (string.IsNullOrEmpty(path)) { ctx.Response.StatusCode = 400; return; }

	path = Path.GetFullPath(path);
	var item = scan.FindResult(path);
	if (item == null) { ctx.Response.StatusCode = 404; return; }

	// Honor the w/q the page requested (falling back to the current settings) so
	// cached browser URLs stay consistent with the bytes they were rendered from.
	int width = int.TryParse(ctx.Request.Query["w"], out int w) ? w : webSettings.ThumbnailWidth;
	int quality = int.TryParse(ctx.Request.Query["q"], out int q) ? q : webSettings.ThumbnailJpegQuality;
	width = Math.Clamp(width, 48, 960);
	quality = Math.Clamp(quality, 10, 95);

	var position = item.ThumbnailTimestamps.Count > 0
		? item.ThumbnailTimestamps[0]
		: TimeSpan.FromSeconds(item.Duration.TotalSeconds * 0.1);

	string cacheKey = $"{path}|{position.TotalSeconds:F2}|{width}|{quality}";

	if (ThumbnailCache.HighMemoryLoad())
		ThumbnailCache.TrimUnderPressure(scan.HqThumbnails, scan.FullThumbnails);
	var jpeg = await scan.HqThumbnails.GetAsync(cacheKey,
		token => ReferenceEquals(scan.FindResult(path), item) ? ScanEngine.ExtractThumbnailJpeg(path, position, width, quality, token) : null,
		ctx.RequestAborted, path);
	if (!ReferenceEquals(scan.FindResult(path), item)) { ctx.Response.StatusCode = 404; return; }
	if (jpeg is not { Length: > 0 }) { ctx.Response.StatusCode = 204; return; }

	ctx.Response.ContentType = "image/jpeg";
	ctx.Response.Headers.CacheControl = "public, max-age=3600";
	await ctx.Response.Body.WriteAsync(jpeg, ctx.RequestAborted);
});

// Full-resolution thumbnail endpoint — extracts at original resolution for the comparison modal.
app.MapGet("/thumbnail/full", async (HttpContext ctx, ScanService scan) => {
	string? path = ctx.Request.Query["path"];
	if (string.IsNullOrEmpty(path)) { ctx.Response.StatusCode = 400; return; }

	path = Path.GetFullPath(path);
	var item = scan.FindResult(path);
	if (item == null) { ctx.Response.StatusCode = 404; return; }

	var position = item.ThumbnailTimestamps.Count > 0
		? item.ThumbnailTimestamps[0]
		: TimeSpan.FromSeconds(item.Duration.TotalSeconds * 0.1);

	string cacheKey = $"{path}|{position.TotalSeconds:F2}|full";

	if (ThumbnailCache.HighMemoryLoad())
		ThumbnailCache.TrimUnderPressure(scan.HqThumbnails, scan.FullThumbnails);
	var jpeg = await scan.FullThumbnails.GetAsync(cacheKey,
		token => ReferenceEquals(scan.FindResult(path), item) ? ScanEngine.ExtractThumbnailJpeg(path, position, 0, 0, token) : null,
		ctx.RequestAborted, path);
	if (!ReferenceEquals(scan.FindResult(path), item)) { ctx.Response.StatusCode = 404; return; }
	if (jpeg is not { Length: > 0 }) { ctx.Response.StatusCode = 204; return; }

	ctx.Response.ContentType = "image/jpeg";
	ctx.Response.Headers.CacheControl = "public, max-age=3600";
	await ctx.Response.Body.WriteAsync(jpeg, ctx.RequestAborted);
});

// CSV export of the current results — same column layout as the GUI export,
// minus the GUI-only Checked column.
app.MapGet("/export/csv", async (HttpContext ctx, ScanService scan) => {
	static string Escape(string? s) {
		s ??= string.Empty;
		return s.Contains(',') || s.Contains('"') || s.Contains('\n') || s.Contains('\r')
			? "\"" + s.Replace("\"", "\"\"") + "\""
			: s;
	}
	var inv = System.Globalization.CultureInfo.InvariantCulture;
	ctx.Response.ContentType = "text/csv; charset=utf-8";
	ctx.Response.Headers.ContentDisposition = "attachment; filename=\"vdf-results.csv\"";
	await using var writer = new StreamWriter(ctx.Response.Body, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
		16 * 1024, leaveOpen: true);
	await writer.WriteLineAsync("GroupId,Path,SizeBytes,Duration,Resolution,Fps,BitrateKbs,AudioFormat,AudioSampleRate,Similarity,DateCreated,IsImage");
	// Keep group members on adjacent rows regardless of list order.
	foreach (var group in scan.Duplicates.GroupBy(i => i.GroupId)) {
		foreach (var item in group) {
			ctx.RequestAborted.ThrowIfCancellationRequested();
			await writer.WriteLineAsync(string.Join(',',
				item.GroupId.ToString(),
				Escape(item.Path),
				item.SizeLong.ToString(inv),
				item.Duration.ToString(null, inv),
				Escape(item.FrameSize),
				item.Fps.ToString(inv),
				item.BitRateKbs.ToString(inv),
				Escape(item.AudioFormat),
				item.AudioSampleRate.ToString(inv),
				item.Similarity.ToString(inv),
				item.DateCreated.ToString("yyyy-MM-dd HH:mm:ss", inv),
				item.IsImage.ToString()));
		}
	}
});

app.MapRazorComponents<VDF.Web.Components.App>()
	.AddInteractiveServerRenderMode();

// Kick off FFmpeg availability check / auto-download in background
var ffmpegSetup = app.Services.GetRequiredService<FFmpegSetupService>();
_ = ffmpegSetup.CheckAndSetupAsync();

app.Run();
