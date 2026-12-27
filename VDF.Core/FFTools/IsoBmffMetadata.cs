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

using System.Buffers.Binary;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace VDF.Core.FFTools;

internal static class IsoBmffMetadata {
	const int MaxMetadataBytes = 8 * 1024 * 1024;
	const int MaxTableEntries = 262144;

	internal static MediaInfo? TryRead(string file, CancellationToken token) {
		token.ThrowIfCancellationRequested();
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
		deadline.CancelAfter(TimeSpan.FromSeconds(8));
		try {
			using var handle = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
				FileOptions.Asynchronous | FileOptions.RandomAccess);
			var reader = new Reader(handle, deadline.Token);
			var result = reader.ReadMovie();
			deadline.Token.ThrowIfCancellationRequested();
			return result;
		}
		catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
		catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or OverflowException) {
			token.ThrowIfCancellationRequested();
			return null;
		}
	}

	static void Require(bool valid) {
		if (!valid) throw new InvalidDataException();
	}
	static uint U32(ReadOnlyMemory<byte> data, int offset) {
		Require(offset >= 0 && data.Length - offset >= 4);
		return BinaryPrimitives.ReadUInt32BigEndian(data.Span[offset..]);
	}
	static ulong U64(ReadOnlyMemory<byte> data, int offset) {
		Require(offset >= 0 && data.Length - offset >= 8);
		return BinaryPrimitives.ReadUInt64BigEndian(data.Span[offset..]);
	}
	static ushort U16(ReadOnlyMemory<byte> data, int offset) {
		Require(offset >= 0 && data.Length - offset >= 2);
		return BinaryPrimitives.ReadUInt16BigEndian(data.Span[offset..]);
	}
	static string Tag(ReadOnlyMemory<byte> data, int offset) {
		Require(offset >= 0 && data.Length - offset >= 4);
		return Encoding.Latin1.GetString(data.Span.Slice(offset, 4));
	}

	readonly record struct Header(string Type, long Start, long Payload, long End);
	readonly record struct Box(string Type, ReadOnlyMemory<byte> Data);
	sealed record Track(uint Id, uint Scale, double Seconds, MediaInfo.StreamInfo Stream);

	static Header HeaderAt(ReadOnlyMemory<byte> bytes, long start, long end) {
		long size = U32(bytes, 0);
		var type = Tag(bytes, 4);
		int header = size == 1 ? 16 : 8;
		if (size == 1) size = checked((long)U64(bytes, 8));
		else if (size == 0) size = end - start;
		Require(size >= header && size <= end - start);
		return new Header(type, start, start + header, start + size);
	}

	static List<Box> Children(ReadOnlyMemory<byte> data, int start = 0) {
		Require(start <= data.Length);
		var boxes = new List<Box>();
		while (start < data.Length) {
			Require(boxes.Count < 256);
			var header = HeaderAt(data[start..], start, data.Length);
			boxes.Add(new Box(header.Type, data.Slice((int)header.Payload, (int)(header.End - header.Payload))));
			start = (int)header.End;
		}
		return boxes;
	}

	static ReadOnlyMemory<byte> One(List<Box> boxes, string name, bool optional = false) {
		int index = boxes.FindIndex(b => b.Type == name);
		if (index < 0 && optional) return default;
		Require(index >= 0 && boxes.FindIndex(index + 1, b => b.Type == name) < 0 && !boxes[index].Data.IsEmpty);
		return boxes[index].Data;
	}

	static (uint Scale, double Seconds) Clock(ReadOnlyMemory<byte> box, bool movie) {
		uint version = U32(box, 0) >> 24;
		Require(version <= 1 && box.Length >= (movie ? 100 : 24) + 12 * version);
		int offset = version == 0 ? 12 : 20;
		uint scale = U32(box, offset);
		Require(scale != 0);
		ulong duration = version == 0 ? U32(box, offset + 4) : U64(box, offset + 4);
		if (duration == (version == 0 ? uint.MaxValue : ulong.MaxValue)) duration = 0;
		return (scale, (double)duration / scale);
	}

	sealed class Reader(SafeFileHandle handle, CancellationToken token) {
		readonly long length = RandomAccess.GetLength(handle);
		int bytesRemaining = MaxMetadataBytes, readsRemaining = 256;

		byte[] Read(long start, int count) {
			Require(start >= 0 && count >= 0 && count <= length - start && count <= bytesRemaining && --readsRemaining >= 0);
			bytesRemaining -= count;
			var data = new byte[count];
			for (int offset = 0; offset < count;) {
				token.ThrowIfCancellationRequested();
				int n = RandomAccess.ReadAsync(handle, data.AsMemory(offset), start + offset, token).AsTask().GetAwaiter().GetResult();
				Require(n > 0);
				offset += n;
			}
			return data;
		}

		Header At(long start) {
			var header = Read(start, 8);
			if (U32(header, 0) == 1) header = [..header, ..Read(start + 8, 8)];
			return HeaderAt(header, start, length);
		}

		ReadOnlyMemory<byte> Payload(Header box) => Read(box.Payload, checked((int)(box.End - box.Payload)));

		internal MediaInfo? ReadMovie() {
			long pos = 0;
			Header movie = default, firstFragment = default;
			var mediaRanges = new List<Header>();
			while (pos < length) {
				var box = At(pos);
				if (pos == 0 && box.Type is not ("ftyp" or "wide" or "free" or "mdat" or "moov")) return null;
				switch (box.Type) {
					case "moov": Require(movie == default); movie = box; break;
					case "mdat": if (box.Payload < box.End) mediaRanges.Add(box); break;
					case "moof": firstFragment = box; break;
				}
				pos = box.End;
				if (firstFragment != default) break;
			}
			Require(movie != default);
			var top = Children(Payload(movie));
			var (movieScale, duration) = Clock(One(top, "mvhd"), true);
			var mvex = One(top, "mvex", true);
			bool fragmented = !mvex.IsEmpty;
			Require(fragmented == (firstFragment != default));
			var tracks = new List<Track>();
			int index = 0;
			foreach (var box in top.Where(b => b.Type == "trak")) {
				Require(index < 32);
				var track = ParseTrack(box.Data, index++, fragmented, duration > 0, mediaRanges);
				if (track == null) continue;
				Require(tracks.All(t => t.Id != track.Id));
				tracks.Add(track);
			}
			Require(tracks.Any(t => t.Stream.CodecType == "video"));
			if (fragmented) {
				var data = At(firstFragment.End);
				Require(data.Type == "mdat" && data.Payload < data.End);
				var extensions = Children(mvex);
				var mehd = One(extensions, "mehd", true);
				double indexedSeconds = IndexedDuration(firstFragment, data, tracks, extensions);
				Require(duration == 0 || Math.Abs(duration - indexedSeconds) <= 1.0 / movieScale);
				if (!mehd.IsEmpty) {
					uint version = U32(mehd, 0);
					Require(version == 0 || version == 1U << 24);
					ulong ticks = version == 0 ? U32(mehd, 4) : U64(mehd, 4);
					if (ticks != 0 && ticks != (version == 0 ? uint.MaxValue : ulong.MaxValue))
						Require(Math.Abs((double)ticks / movieScale - indexedSeconds) <= 1.0 / movieScale);
				}
				duration = indexedSeconds;
			}
			else {
				Require(mediaRanges.Count > 0);
				if (duration == 0) duration = tracks.Max(t => t.Seconds);
			}
			Require(duration > 0 && duration < TimeSpan.MaxValue.TotalSeconds && RandomAccess.GetLength(handle) == length);
			if (duration < 1 && !fragmented) {
				var video = tracks.Where(t => t.Stream.CodecType == "video").MaxBy(t => (long)t.Stream.Width * t.Stream.Height)!;
				if (video.Seconds > 0) duration = Math.Min(duration, video.Seconds);
			}
			return new MediaInfo {
				Duration = MediaInfo.ScanDuration(TimeSpan.FromSeconds(duration)),
				Streams = tracks.Select(t => t.Stream).ToArray()
			};
		}

		Track? ParseTrack(ReadOnlyMemory<byte> data, int index, bool fragmented, bool hasMovieDuration, List<Header> ranges) {
			var track = Children(data);
			Require((!fragmented && hasMovieDuration) || One(track, "edts", true).IsEmpty);
			var media = Children(One(track, "mdia"));
			var handler = One(media, "hdlr");
			string type = Tag(handler, 8);
			if (type is not ("soun" or "vide")) return null;
			var tkhd = One(track, "tkhd");
			uint version = U32(tkhd, 0) >> 24;
			Require(version <= 1 && tkhd.Length >= (version == 0 ? 84 : 96));
			uint trackId = U32(tkhd, version == 0 ? 12 : 20);
			Require(trackId != 0);
			var (scale, seconds) = Clock(One(media, "mdhd"), false);
			var minf = Children(One(media, "minf"));
			var refs = One(Children(One(minf, "dinf")), "dref");
			Require(U32(refs, 0) == 0 && U32(refs, 4) == 1);
			var reference = Children(refs, 8);
			Require(reference.Count == 1 && reference[0].Type == "url " && U32(reference[0].Data, 0) == 1);
			var table = Children(One(minf, "stbl"));
			var stsd = One(table, "stsd");
			Require(U32(stsd, 0) == 0 && U32(stsd, 4) == 1);
			var descriptions = Children(stsd, 8);
			Require(descriptions.Count == 1);
			var entry = descriptions[0];
			var stream = new MediaInfo.StreamInfo {
				Index = index.ToString(CultureInfo.InvariantCulture), CodecType = type == "vide" ? "video" : "audio",
				CodecName = entry.Type switch { "avc1" or "avc3" => "h264", "hvc1" or "hev1" => "hevc",
					"av01" => "av1", "vp09" => "vp9", _ => entry.Type },
				CodecLongName = "", ChannelLayout = "", HdrFormat = "", PixelFormat = ""
			};
			Require(U16(entry.Data, 6) == 1 && entry.Type is not ("encv" or "enca"));
			if (type == "vide") {
				Require(entry.Data.Length >= 78);
				stream.Width = U16(entry.Data, 24);
				stream.Height = U16(entry.Data, 26);
				Require(stream.Width > 0 && stream.Height > 0);
			}
			else {
				Require(entry.Data.Length >= 28 && U16(entry.Data, 8) == 0);
				stream.Channels = U16(entry.Data, 16);
				stream.SampleRate = (int)(U32(entry.Data, 24) >> 16);
				Require(stream.Channels > 0 && stream.SampleRate > 0);
			}
			if (!fragmented) SampleTables(table, scale, stream, ranges);
			return new Track(trackId, scale, seconds, stream);
		}

		void SampleTables(List<Box> table, uint scale, MediaInfo.StreamInfo stream, List<Header> ranges) {
			var times = One(table, "stts");
			uint rows = U32(times, 4);
			Require(U32(times, 0) == 0 && rows > 0 && rows <= MaxTableEntries && times.Length == 8L + 8L * rows);
			ulong count = 0, ticks = 0;
			for (int i = 8; i < times.Length; i += 8) {
				if ((i & 2047) == 8) token.ThrowIfCancellationRequested();
				uint n = U32(times, i), delta = U32(times, i + 4);
				Require(n > 0 && delta > 0);
				count += n;
				ticks = checked(ticks + (ulong)n * delta);
			}
			var sizes = One(table, "stsz");
			uint fixedSize = U32(sizes, 4);
			Require(U32(sizes, 0) == 0 && U32(sizes, 8) == count && sizes.Length == (fixedSize > 0 ? 12 : 12L + 4L * (long)count));
			var offsets = One(table, "stco", true);
			int width = offsets.IsEmpty ? 8 : 4;
			if (offsets.IsEmpty) offsets = One(table, "co64");
			uint chunks = U32(offsets, 4);
			Require(U32(offsets, 0) == 0 && chunks > 0 && offsets.Length == 8L + (long)width * chunks);
			var mapping = One(table, "stsc");
			uint runs = U32(mapping, 4);
			Require(U32(mapping, 0) == 0 && runs > 0 && runs <= MaxTableEntries && mapping.Length == 8L + 12L * runs && U32(mapping, 8) == 1);
			Require(chunks <= MaxTableEntries && (fixedSize != 0 || count <= MaxTableEntries));
			ulong mapped = 0, bytes = 0;
			for (int i = 8; i < mapping.Length; i += 12) {
				if ((i & 1023) == 8) token.ThrowIfCancellationRequested();
				uint first = U32(mapping, i), perChunk = U32(mapping, i + 4);
				ulong next = i + 12 < mapping.Length ? U32(mapping, i + 12) : (ulong)chunks + 1;
				Require(next > first && first <= chunks && perChunk > 0 && U32(mapping, i + 8) == 1);
				Require(checked(mapped + (next - first) * perChunk) <= count);
				for (uint chunk = first - 1; chunk < next - 1; chunk++) {
					if ((chunk & 255) == 0) token.ThrowIfCancellationRequested();
					int field = 8 + (int)chunk * width;
					ulong offset = width == 4 ? U32(offsets, field) : U64(offsets, field);
					ulong chunkBytes = (ulong)fixedSize * perChunk;
					if (fixedSize == 0)
						for (ulong j = mapped; j < mapped + perChunk; j++) {
							if ((j & 1023) == 0) token.ThrowIfCancellationRequested();
							chunkBytes += U32(sizes, 12 + (int)j * 4);
						}
					Require(chunkBytes > 0 && ranges.Any(m => offset >= (ulong)m.Payload && offset < (ulong)m.End && chunkBytes <= (ulong)m.End - offset));
					mapped += perChunk;
					bytes = checked(bytes + chunkBytes);
				}
			}
			Require(mapped == count);
			if (stream.CodecType == "video") stream.FrameRate = (float)((double)count * scale / ticks);
			if (bytes > 0) stream.BitRate = checked((long)((double)bytes * 8 * scale / ticks));
		}

		double IndexedDuration(Header first, Header firstData, List<Track> tracks, List<Box> extensions) {
			Require(firstData.End <= length - 16);
			// The 16-byte EOF locator avoids walking thousands of moof/mdat pairs on network volumes.
			var locator = Read(length - 16, 16);
			Require(U32(locator, 0) == 16 && Tag(locator, 4) == "mfro" && U32(locator, 8) == 0);
			long mfraStart = length - U32(locator, 12);
			Require(mfraStart >= firstData.End);
			var mfra = At(mfraStart);
			Require(mfra.Type == "mfra" && mfra.End == length);
			var index = Children(Payload(mfra));
			Require(index.Count > 1 && index[^1].Type == "mfro" && One(index, "mfro").Span.SequenceEqual(locator.AsSpan(8)));
			var offsets = new Dictionary<uint, long>();
			foreach (var tfra in index.Where(b => b.Type == "tfra")) {
				var data = tfra.Data;
				uint version = U32(data, 0), lengths = U32(data, 8), count = U32(data, 12);
				Require((version == 0 || version == 1U << 24) && lengths <= 63 && count > 0);
				int field = version == 0 ? 4 : 8;
				int stride = 2 * field + 3 + (int)((lengths & 3) + ((lengths >> 2) & 3) + (lengths >> 4));
				Require(data.Length == 16L + (long)stride * count);
				int last = data.Length - stride + field;
				long offset = field == 4 ? U32(data, last) : checked((long)U64(data, last));
				Require(offsets.TryAdd(U32(data, 4), offset));
			}
			// A common terminal moof containing every A/V track makes its end conclusive.
			Require(tracks.All(t => offsets.ContainsKey(t.Id)));
			long lastMoof = offsets[tracks[0].Id];
			Require(tracks.All(t => offsets[t.Id] == lastMoof) && lastMoof >= 0 && lastMoof < mfraStart);
			Require(lastMoof == first.Start || lastMoof >= firstData.End);
			var moof = At(lastMoof);
			Require(moof.Type == "moof");
			var mdat = At(moof.End);
			Require(mdat.Type == "mdat" && mdat.Payload < mdat.End && mdat.End == mfraStart);
			if (first.Start != lastMoof) FragmentEnds(first, firstData, tracks, extensions, true);
			var ends = FragmentEnds(moof, mdat, tracks, extensions, first.Start == lastMoof);
			foreach (var track in tracks)
				Require(track.Seconds == 0 || Math.Abs(track.Seconds - ends[track.Id]) <= 1.0 / track.Scale);
			return ends.Values.Max();
		}

		Dictionary<uint, double> FragmentEnds(Header moof, Header mdat, List<Track> tracks, List<Box> extensions, bool first) {
			var ends = new Dictionary<uint, double>();
			long implicitBase = moof.Start;
			foreach (var traf in Children(Payload(moof)).Where(b => b.Type == "traf")) {
				var boxes = Children(traf.Data);
				var tfhd = One(boxes, "tfhd");
				uint id = U32(tfhd, 4);
				var track = tracks.Find(t => t.Id == id);
				Require(track != null);
				var tfdt = One(boxes, "tfdt");
				uint version = U32(tfdt, 0);
				Require(version == 0 || version == 1U << 24);
				ulong clock = version == 0 ? U32(tfdt, 4) : U64(tfdt, 4);
				Require(!first || clock == 0);
				uint flags = U32(tfhd, 0);
				Require((flags & ~0x02003bU) == 0);
				int pos = 8;
				long baseOffset = (flags & 0x020000) != 0 ? moof.Start : implicitBase;
				if ((flags & 1) != 0) {
					baseOffset = checked((long)U64(tfhd, pos));
					pos += 8;
				}
				if ((flags & 2) != 0) {
					Require(U32(tfhd, pos) == 1);
					pos += 4;
				}
				uint defaultDuration = 0, defaultSize = 0;
				foreach (var trex in extensions.Where(b => b.Type == "trex" && U32(b.Data, 4) == id)) {
					Require(U32(trex.Data, 8) == 1);
					defaultDuration = U32(trex.Data, 12);
					defaultSize = U32(trex.Data, 16);
				}
				if ((flags & 8) != 0) { defaultDuration = U32(tfhd, pos); pos += 4; }
				if ((flags & 16) != 0) { defaultSize = U32(tfhd, pos); pos += 4; }
				if ((flags & 32) != 0) pos += 4;
				Require(pos == tfhd.Length);
				double end = 0;
				long nextByte = baseOffset;
				foreach (var trun in boxes.Where(b => b.Type == "trun")) {
					uint runFlags = U32(trun.Data, 0);
					if ((runFlags & 1) != 0)
						nextByte = checked(baseOffset + unchecked((int)U32(trun.Data, 8)));
					end = Math.Max(end, EndOfRun(trun.Data, defaultDuration, defaultSize, ref clock, ref nextByte, mdat));
				}
				Require(end > 0 && ends.TryAdd(id, end / track!.Scale));
				implicitBase = nextByte;
			}
			Require(ends.Count == tracks.Count);
			return ends;
		}

		double EndOfRun(ReadOnlyMemory<byte> data, uint defaultDuration, uint defaultSize, ref ulong clock, ref long nextByte, Header mdat) {
			uint flags = U32(data, 0), count = U32(data, 4);
			Require((flags & ~0x01000f05U) == 0 && count > 0 && count <= MaxTableEntries);
			int pos = 8 + ((flags & 1) != 0 ? 4 : 0) + ((flags & 4) != 0 ? 4 : 0);
			int stride = 4 * System.Numerics.BitOperations.PopCount(flags & 0xf00U);
			Require(data.Length == pos + (long)stride * count && nextByte >= mdat.Payload && nextByte < mdat.End);
			double end = 0;
			for (int i = 0; i < count; i++, pos += stride) {
				if ((i & 255) == 0) token.ThrowIfCancellationRequested();
				uint duration = (flags & 0x100) != 0 ? U32(data, pos) : defaultDuration;
				uint size = (flags & 0x200) != 0 ? U32(data, pos + ((flags & 0x100) != 0 ? 4 : 0)) : defaultSize;
				Require(duration > 0 && size > 0 && size <= mdat.End - nextByte);
				nextByte += size;
				long compositionOffset = 0;
				if ((flags & 0x800) != 0) {
					uint raw = U32(data, pos + stride - 4);
					compositionOffset = (flags >> 24) == 0 ? (long)raw : unchecked((int)raw);
				}
				clock = checked(clock + duration);
				end = Math.Max(end, (double)clock + compositionOffset);
			}
			return end;
		}
	}
}
