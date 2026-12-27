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


using System.Collections.Concurrent;

namespace VDF.Web.Services;

/// <summary>One decode per key. A disconnected viewer cannot cancel another viewer's frame.</summary>
internal sealed class ThumbnailCache(SemaphoreSlim decoders, int maxEntries, long maxBytes,
	Func<bool>? memoryPressure = null) {
	sealed class Request(string? path) {
		internal string? Path => path;
		internal readonly CancellationTokenSource Cancellation = new();
		internal Task<byte[]?> Task = null!;
		internal int Viewers;
	}

	readonly object gate = new();
	readonly Dictionary<string, Request> pending = new();
	readonly LinkedList<string> recent = new();
	readonly Dictionary<string, (LinkedListNode<string> Node, string? Path)> positions = new();
	long bytes;
	internal ConcurrentDictionary<string, byte[]> Frames { get; } = new();

	// An idle cache can hold large full-size frames even while only HQ cards
	// are requested. Trim each cache separately, without taking both locks.
	internal static void TrimUnderPressure(ThumbnailCache hq, ThumbnailCache full) {
		hq.TrimColdFrames();
		full.TrimColdFrames();
	}

	void TrimColdFrames() {
		lock (gate) {
			while (bytes > maxBytes / 4 && recent.Last is { } oldest)
				Evict(oldest);
		}
	}

	internal void Clear() {
		lock (gate) {
			Frames.Clear();
			positions.Clear();
			recent.Clear();
			bytes = 0;
			var interrupted = pending.Values.ToArray();
			pending.Clear();
			foreach (var work in interrupted) work.Cancellation.Cancel();
		}
	}

	internal void RemoveMissing(Func<string, bool> retained) {
		lock (gate) {
			var stale = positions.Values
				.Where(pair => pair.Path is string path && !retained(path))
				.Select(pair => pair.Node)
				.ToArray();
			foreach (var node in stale)
				Evict(node);
			foreach (var pair in pending.Where(pair => pair.Value.Path != null && !retained(pair.Value.Path)).ToArray()) {
				pending.Remove(pair.Key);
				pair.Value.Cancellation.Cancel();
			}
		}
	}

	void Evict(LinkedListNode<string> node) {
		positions.Remove(node.Value);
		recent.Remove(node);
		if (Frames.TryRemove(node.Value, out var removed)) {
			bytes -= removed.Length;
		}
	}

	internal static bool HighMemoryLoad() {
		var info = GC.GetGCMemoryInfo();
		return info.HighMemoryLoadThresholdBytes > 0 && info.MemoryLoadBytes >= info.HighMemoryLoadThresholdBytes;
	}

	internal async Task<byte[]?> GetAsync(string key, Func<CancellationToken, byte[]?> decode, CancellationToken token,
		string? path = null) {
		token.ThrowIfCancellationRequested();
		Request work;
		lock (gate) {
			if (Frames.TryGetValue(key, out var frame)) {
				if (positions.TryGetValue(key, out var node)) {
					recent.Remove(node.Node);
					recent.AddFirst(node.Node);
				}
				return frame;
			}
			if (!pending.TryGetValue(key, out work!)) {
				pending[key] = work = new Request(path);
				work.Task = RunAsync(key, work, decode);
			}
			work.Viewers++;
		}
		try {
			return await work.Task.WaitAsync(token);
		}
		finally {
			lock (gate) {
				if (--work.Viewers == 0 && pending.GetValueOrDefault(key) == work) {
					pending.Remove(key);
					work.Cancellation.Cancel();
				}
			}
		}
	}

	async Task<byte[]?> RunAsync(string key, Request work, Func<CancellationToken, byte[]?> decode) {
		var token = work.Cancellation.Token;
		try {
			await decoders.WaitAsync(token).ConfigureAwait(false);
			byte[]? frame;
			try { frame = await Task.Run(() => decode(token), token).ConfigureAwait(false); }
			finally { decoders.Release(); }
			if (frame is not { Length: > 0 } || frame.Length > maxBytes) return frame;
			lock (gate) {
				if (pending.GetValueOrDefault(key) != work) return null;
				// Under system pressure keep serving original bytes, evict cold entries
				// before retaining the latest frame. Restore the normal budget automatically.
				long budget = memoryPressure?.Invoke() == true ? maxBytes / 4 : maxBytes;
				while ((positions.Count >= maxEntries || bytes + frame.Length > budget) &&
					recent.Last is { } oldest)
					Evict(oldest);
				if (frame.Length > budget) return frame;
				positions[key] = (recent.AddFirst(key), work.Path);
				Frames[key] = frame;
				bytes += frame.Length;
			}
			return frame;
		}
		finally {
			lock (gate) {
				if (pending.GetValueOrDefault(key) == work) pending.Remove(key);
				work.Cancellation.Dispose();
			}
		}
	}
}
