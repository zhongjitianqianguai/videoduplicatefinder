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

using System.Security;
using System.Text;
using System.Linq;
using Microsoft.Win32;

namespace VDF.GUI.Utils {
	internal static class StartupRegistration {
		const string WindowsRunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
		const string WindowsValueName = "VideoDuplicateFinder";
		const string LinuxFileName = "videoduplicatefinder.desktop";
		const string MacFileName = "com.0x90d.videoduplicatefinder.plist";

		public static bool IsEnabled() {
			if (OperatingSystem.IsWindows()) {
				using var key = Registry.CurrentUser.OpenSubKey(WindowsRunKey);
				return key?.GetValue(WindowsValueName) is string command && !string.IsNullOrWhiteSpace(command);
			}
			if (OperatingSystem.IsLinux()) return File.Exists(GetLinuxPath());
			if (OperatingSystem.IsMacOS()) return File.Exists(GetMacPath());
			return false;
		}

		public static void SetEnabled(bool enabled) {
			if (OperatingSystem.IsWindows()) {
				if (enabled) {
					using var key = Registry.CurrentUser.CreateSubKey(WindowsRunKey)
						?? throw new InvalidOperationException("The Windows startup registry key is unavailable.");
					key.SetValue(WindowsValueName, string.Join(" ", GetLaunchArguments().Select(QuoteWindowsArgument)));
				}
				else {
					using var key = Registry.CurrentUser.OpenSubKey(WindowsRunKey, true);
					key?.DeleteValue(WindowsValueName, false);
				}
				return;
			}
			if (OperatingSystem.IsLinux()) {
				SetFileEnabled(GetLinuxPath(), enabled, () =>
					"[Desktop Entry]\nType=Application\nName=Video Duplicate Finder\nExec=" +
					string.Join(" ", GetLaunchArguments().Select(QuoteDesktopArgument)) +
					"\nTerminal=false\nX-GNOME-Autostart-enabled=true\n");
				return;
			}
			if (OperatingSystem.IsMacOS()) {
				SetFileEnabled(GetMacPath(), enabled, () => {
					var arguments = string.Concat(GetLaunchArguments().Select(arg =>
						"\t\t\t<string>" + SecurityElement.Escape(arg) + "</string>\n"));
					return "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
						"<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n" +
						"<plist version=\"1.0\">\n\t<dict>\n" +
						"\t\t<key>Label</key>\n\t\t<string>com.0x90d.videoduplicatefinder</string>\n" +
						"\t\t<key>ProgramArguments</key>\n\t\t<array>\n" + arguments + "\t\t</array>\n" +
						"\t\t<key>RunAtLoad</key>\n\t\t<true/>\n\t</dict>\n</plist>\n";
				});
				return;
			}
			throw new PlatformNotSupportedException();
		}

		static string[] GetLaunchArguments() {
			string executable = Environment.ProcessPath ?? throw new InvalidOperationException("The application executable path is unavailable.");
			var args = new List<string> { executable };
			if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase)) {
				string entry = Environment.GetCommandLineArgs()[0];
				if (!entry.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
					throw new InvalidOperationException("The application entry point is unavailable.");
				args.Add(Path.GetFullPath(entry));
			}
			if (Program.StartupSettingsPath is { } settingsPath) {
				args.Add("--settings");
				args.Add(settingsPath);
			}
			return args.ToArray();
		}

		static string QuoteWindowsArgument(string argument) => "\"" + argument + "\"";

		static string QuoteDesktopArgument(string argument) => "\"" + argument
			.Replace("\\", "\\\\\\\\")
			.Replace("\"", "\\\\\"")
			.Replace("`", "\\\\`")
			.Replace("$", "\\\\$")
			.Replace("%", "%%") + "\"";

		static string GetLinuxPath() {
			string? configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
			if (string.IsNullOrWhiteSpace(configHome) || !Path.IsPathRooted(configHome))
				configHome = Path.Combine(GetHomePath(), ".config");
			return Path.Combine(configHome, "autostart", LinuxFileName);
		}

		static string GetMacPath() => Path.Combine(GetHomePath(), "Library", "LaunchAgents", MacFileName);

		static string GetHomePath() {
			string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
			return !string.IsNullOrWhiteSpace(home) ? home : throw new InvalidOperationException("The user home directory is unavailable.");
		}

		static void SetFileEnabled(string path, bool enabled, Func<string> createContent) {
			if (!enabled) {
				File.Delete(path);
				return;
			}
			Directory.CreateDirectory(Path.GetDirectoryName(path)!);
			string temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
			try {
				File.WriteAllText(temporaryPath, createContent(), new UTF8Encoding(false));
				File.Move(temporaryPath, path, true);
			}
			finally {
				File.Delete(temporaryPath);
			}
		}
	}
}
