// /*
//     Copyright (C) 2026 0x90d
//     This file is part of VideoDuplicateFinder
//     VideoDuplicateFinder is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published by
//     the Free Software Foundation, either version 3 of the License, or
//     (at your option) any later version.
//     VideoDuplicateFinder is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY; without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU Affero General Public License for more details.
//     You should have received a copy of the GNU Affero General Public License
//     along with VideoDuplicateFinder.  If not, see <http://www.gnu.org/licenses/>.
// */
//

using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace VDF.CLI.Output {
	internal sealed record VideoReviewFileIdentity {
		VideoReviewFileIdentity(
			string normalizedPath, long fileSize, long lastWriteTimeUtcTicks, int algorithmVersion) {
			NormalizedPath = normalizedPath;
			FileSize = fileSize;
			LastWriteTimeUtcTicks = lastWriteTimeUtcTicks;
			AlgorithmVersion = algorithmVersion;
		}

		public string NormalizedPath { get; }
		public long FileSize { get; }
		public long LastWriteTimeUtcTicks { get; }
		public int AlgorithmVersion { get; }

		public static VideoReviewFileIdentity Create(
			string path, long fileSize, long lastWriteTimeUtcTicks, int algorithmVersion) {
			ArgumentException.ThrowIfNullOrWhiteSpace(path);
			ArgumentOutOfRangeException.ThrowIfNegative(fileSize);
			if (lastWriteTimeUtcTicks < DateTime.MinValue.Ticks ||
				lastWriteTimeUtcTicks > DateTime.MaxValue.Ticks)
				throw new ArgumentOutOfRangeException(nameof(lastWriteTimeUtcTicks));

			return new VideoReviewFileIdentity(
				NormalizePath(path), fileSize, lastWriteTimeUtcTicks, algorithmVersion);
		}

		public static VideoReviewFileIdentity FromFile(FileInfo file, int algorithmVersion) {
			ArgumentNullException.ThrowIfNull(file);
			file.Refresh();
			if (!file.Exists)
				throw new FileNotFoundException("Video file not found.", file.FullName);

			return Create(file.FullName, file.Length, file.LastWriteTimeUtc.Ticks, algorithmVersion);
		}

		static string NormalizePath(string path) {
			string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
			return OperatingSystem.IsWindows() ? normalized.ToUpperInvariant() : normalized;
		}
	}

	internal sealed record VideoReviewFeatureCacheEntry(
		VideoReviewFileIdentity Identity,
		IReadOnlyList<byte[]> GrayFrames,
		byte[] ContactSheetJpeg);

	internal sealed class VideoReviewFeatureCache {
		const int FormatVersion = 1;
		const int ChecksumLength = 32;
		const int MaxPathByteLength = 128 * 1024;
		const int MaxContactSheetByteLength = 64 * 1024 * 1024;
		static readonly byte[] Magic = "VDFVRC01"u8.ToArray();
		static readonly UTF8Encoding StrictUtf8 = new(false, true);
		readonly string _cacheDirectory;
		// The pair pass revisits the same endpoints. Always verify the current on-disk
		// bytes first, including when replacement preserved file size and timestamps.
		readonly long decodedBudget;
		readonly object[] readGates = [new(), new(), new(), new()];
		readonly Dictionary<VideoReviewFileIdentity, LinkedListNode<Decoded>> decoded = new();
		readonly LinkedList<Decoded> recent = new();
		long decodedBytes;
		sealed record Decoded(VideoReviewFeatureCacheEntry Entry, byte[] Digest, long Bytes);

		public const int FrameCount = 21;
		public const int FrameWidth = 160;
		public const int FrameHeight = 90;
		public const int FrameByteLength = FrameWidth * FrameHeight;

		public VideoReviewFeatureCache(string cacheDirectory, long decodedBudget = 64L * 1024 * 1024) {
			ArgumentException.ThrowIfNullOrWhiteSpace(cacheDirectory);
			_cacheDirectory = Path.GetFullPath(cacheDirectory);
			this.decodedBudget = decodedBudget;
		}

		public string GetCacheFilePath(VideoReviewFileIdentity identity) {
			ArgumentNullException.ThrowIfNull(identity);
			string pathKey = GetPathKey(identity);
			return Path.Combine(_cacheDirectory, $"{pathKey}.vdf-review-cache");
		}

		/// <summary>
		/// Stable, directly viewable contact sheet written beside the binary feature
		/// cache. Keeping this as a normal JPEG lets later GUI and manual reviews open
		/// the already-extracted frames without decoding the source video again.
		/// </summary>
		public string GetContactSheetFilePath(VideoReviewFileIdentity identity) {
			ArgumentNullException.ThrowIfNull(identity);
			return Path.Combine(_cacheDirectory, $"{GetPathKey(identity)}.jpg");
		}

		public VideoReviewFeatureCacheEntry? Load(
			VideoReviewFileIdentity expectedIdentity, bool ensureContactSheet = true) {
			ArgumentNullException.ThrowIfNull(expectedIdentity);
			string cachePath = GetCacheFilePath(expectedIdentity);
			if (!File.Exists(cachePath))
				return null;

			try {
				// One decoder per stripe coalesces concurrent reads of a hot endpoint,
				// while unrelated files can still decompress in parallel.
				VideoReviewFeatureCacheEntry? entry;
				lock (readGates[(uint)expectedIdentity.GetHashCode() % (uint)readGates.Length])
					entry = ReadAndValidate(cachePath, expectedIdentity, reuse: !ensureContactSheet);
				if (entry != null && ensureContactSheet)
					EnsureContactSheetSidecar(entry);
				return entry;
			}
			catch (Exception ex) when (IsCacheMissException(ex)) {
				return null;
			}
		}

		void EnsureContactSheetSidecar(VideoReviewFeatureCacheEntry entry) {
			string path = GetContactSheetFilePath(entry.Identity);
			if (File.Exists(path)) {
				byte[] existing = File.ReadAllBytes(path);
				if (existing.AsSpan().SequenceEqual(entry.ContactSheetJpeg)) return;
			}

			Directory.CreateDirectory(_cacheDirectory);
			string tempPath = Path.Combine(
				_cacheDirectory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
			try {
				using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write,
					FileShare.None, 128 * 1024, FileOptions.WriteThrough)) {
					output.Write(entry.ContactSheetJpeg);
					output.Flush(flushToDisk: true);
				}
				File.Move(tempPath, path, overwrite: true);
			}
			finally {
				if (File.Exists(tempPath)) File.Delete(tempPath);
			}
		}

		public void Save(VideoReviewFeatureCacheEntry entry) {
			ArgumentNullException.ThrowIfNull(entry);
			ValidateEntry(entry);

			Directory.CreateDirectory(_cacheDirectory);
			string cachePath = GetCacheFilePath(entry.Identity);
			string contactSheetPath = GetContactSheetFilePath(entry.Identity);
			string tempPath = Path.Combine(
				_cacheDirectory, $".{Path.GetFileName(cachePath)}.{Guid.NewGuid():N}.tmp");
			string contactSheetTempPath = Path.Combine(
				_cacheDirectory, $".{Path.GetFileName(contactSheetPath)}.{Guid.NewGuid():N}.tmp");
			try {
				byte[] cacheBytes = BuildCacheBytes(entry);
				using (var output = new FileStream(
					tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024,
					FileOptions.WriteThrough)) {
					output.Write(cacheBytes);
					output.Flush(flushToDisk: true);
				}

				using (var contactSheetOutput = new FileStream(
					contactSheetTempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
					128 * 1024, FileOptions.WriteThrough)) {
					contactSheetOutput.Write(entry.ContactSheetJpeg);
					contactSheetOutput.Flush(flushToDisk: true);
				}
				File.Move(contactSheetTempPath, contactSheetPath, overwrite: true);
				File.Move(tempPath, cachePath, overwrite: true);
			}
			finally {
				if (File.Exists(tempPath))
					File.Delete(tempPath);
				if (File.Exists(contactSheetTempPath))
					File.Delete(contactSheetTempPath);
			}
		}

		static string GetPathKey(VideoReviewFileIdentity identity) {
			byte[] pathBytes = StrictUtf8.GetBytes(identity.NormalizedPath);
			return Convert.ToHexString(SHA256.HashData(pathBytes)).ToLowerInvariant();
		}

		static byte[] BuildCacheBytes(VideoReviewFeatureCacheEntry entry) {
			byte[] pathBytes = StrictUtf8.GetBytes(entry.Identity.NormalizedPath);
			byte[] rawFrames = FlattenFrames(entry.GrayFrames);
			byte[] compressedFrames = Compress(rawFrames);

			using var body = new MemoryStream();
			using (var writer = new BinaryWriter(body, StrictUtf8, leaveOpen: true)) {
				writer.Write(Magic);
				writer.Write(FormatVersion);
				writer.Write(entry.Identity.AlgorithmVersion);
				writer.Write(entry.Identity.FileSize);
				writer.Write(entry.Identity.LastWriteTimeUtcTicks);
				writer.Write(FrameCount);
				writer.Write(FrameWidth);
				writer.Write(FrameHeight);
				writer.Write(pathBytes.Length);
				writer.Write(compressedFrames.Length);
				writer.Write(entry.ContactSheetJpeg.Length);
				writer.Write(pathBytes);
				writer.Write(compressedFrames);
				writer.Write(entry.ContactSheetJpeg);
			}

			byte[] bodyBytes = body.ToArray();
			byte[] checksum = SHA256.HashData(bodyBytes);
			var output = GC.AllocateUninitializedArray<byte>(bodyBytes.Length + checksum.Length);
			Buffer.BlockCopy(bodyBytes, 0, output, 0, bodyBytes.Length);
			Buffer.BlockCopy(checksum, 0, output, bodyBytes.Length, checksum.Length);
			return output;
		}

		VideoReviewFeatureCacheEntry? ReadAndValidate(
			string cachePath, VideoReviewFileIdentity expectedIdentity, bool reuse) {
			using var file = File.OpenRead(cachePath);
			long length = file.Length;
			if (length < MinimumCacheByteLength || length > MaximumCacheByteLength)
				return null;
			int size = checked((int)length);
			byte[] bytes = ArrayPool<byte>.Shared.Rent(size);
			try {
				file.ReadExactly(bytes.AsSpan(0, size));
				return ReadVerified(bytes, size - ChecksumLength, expectedIdentity, reuse);
			}
			finally {
				ArrayPool<byte>.Shared.Return(bytes);
			}
		}

		VideoReviewFeatureCacheEntry? ReadVerified(
			byte[] bytes, int bodyLength, VideoReviewFileIdentity expectedIdentity, bool reuse) {
			ReadOnlySpan<byte> expectedChecksum = bytes.AsSpan(bodyLength, ChecksumLength);
			byte[] actualChecksum = SHA256.HashData(bytes.AsSpan(0, bodyLength));
			if (!CryptographicOperations.FixedTimeEquals(expectedChecksum, actualChecksum))
				return null;
			if (reuse) {
				lock (decoded) {
					if (decoded.TryGetValue(expectedIdentity, out var node) &&
						actualChecksum.AsSpan().SequenceEqual(node.Value.Digest)) {
						recent.Remove(node);
						recent.AddFirst(node);
						return node.Value.Entry;
					}
				}
			}

			using var body = new MemoryStream(bytes, 0, bodyLength, writable: false);
			using var reader = new BinaryReader(body, StrictUtf8, leaveOpen: true);
			if (!reader.ReadBytes(Magic.Length).AsSpan().SequenceEqual(Magic))
				return null;
			if (reader.ReadInt32() != FormatVersion)
				return null;

			int algorithmVersion = reader.ReadInt32();
			long fileSize = reader.ReadInt64();
			long lastWriteTimeUtcTicks = reader.ReadInt64();
			if (reader.ReadInt32() != FrameCount ||
				reader.ReadInt32() != FrameWidth || reader.ReadInt32() != FrameHeight)
				return null;

			int pathByteLength = reader.ReadInt32();
			int compressedFrameByteLength = reader.ReadInt32();
			int contactSheetByteLength = reader.ReadInt32();
			if (pathByteLength <= 0 || pathByteLength > MaxPathByteLength ||
				compressedFrameByteLength <= 0 || compressedFrameByteLength > MaxCompressedFrameByteLength ||
				contactSheetByteLength < 4 || contactSheetByteLength > MaxContactSheetByteLength)
				return null;
			if ((long)pathByteLength + compressedFrameByteLength + contactSheetByteLength !=
				body.Length - body.Position)
				return null;

			string normalizedPath = StrictUtf8.GetString(reader.ReadBytes(pathByteLength));
			var storedIdentity = VideoReviewFileIdentity.Create(
				normalizedPath, fileSize, lastWriteTimeUtcTicks, algorithmVersion);
			if (storedIdentity != expectedIdentity || storedIdentity.NormalizedPath != normalizedPath)
				return null;

			byte[] compressedFrames = reader.ReadBytes(compressedFrameByteLength);
			byte[] rawFrames = Decompress(compressedFrames);
			byte[] contactSheetJpeg = reader.ReadBytes(contactSheetByteLength);
			if (body.Position != body.Length || !IsJpeg(contactSheetJpeg))
				return null;

			var frames = new byte[FrameCount][];
			for (int index = 0; index < frames.Length; index++) {
				frames[index] = GC.AllocateUninitializedArray<byte>(FrameByteLength);
				Buffer.BlockCopy(rawFrames, index * FrameByteLength, frames[index], 0, FrameByteLength);
			}

			var entry = new VideoReviewFeatureCacheEntry(storedIdentity, frames, contactSheetJpeg);
			long cost = RawFrameByteLength + contactSheetJpeg.Length + 2L * normalizedPath.Length + ChecksumLength;
			if (reuse && cost <= decodedBudget) {
				lock (decoded) {
					if (decoded.Remove(expectedIdentity, out var prior)) {
						recent.Remove(prior);
						decodedBytes -= prior.Value.Bytes;
					}
					while (decodedBytes + cost > decodedBudget && recent.Last is { } oldest) {
						decoded.Remove(oldest.Value.Entry.Identity);
						decodedBytes -= oldest.Value.Bytes;
						recent.RemoveLast();
					}
					decoded[expectedIdentity] = recent.AddFirst(new Decoded(entry, actualChecksum, cost));
					decodedBytes += cost;
				}
			}
			return entry;
		}

		static byte[] FlattenFrames(IReadOnlyList<byte[]> frames) {
			var rawFrames = GC.AllocateUninitializedArray<byte>(RawFrameByteLength);
			for (int index = 0; index < frames.Count; index++)
				Buffer.BlockCopy(frames[index], 0, rawFrames, index * FrameByteLength, FrameByteLength);
			return rawFrames;
		}

		static byte[] Compress(byte[] rawFrames) {
			using var compressed = new MemoryStream();
			using (var brotli = new BrotliStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
				brotli.Write(rawFrames);
			return compressed.ToArray();
		}

		static byte[] Decompress(byte[] compressedFrames) {
			using var input = new MemoryStream(compressedFrames, writable: false);
			using var brotli = new BrotliStream(input, CompressionMode.Decompress);
			var rawFrames = GC.AllocateUninitializedArray<byte>(RawFrameByteLength);
			int offset = 0;
			while (offset < rawFrames.Length) {
				int read = brotli.Read(rawFrames, offset, rawFrames.Length - offset);
				if (read == 0)
					throw new InvalidDataException("The cached frame block is truncated.");
				offset += read;
			}
			if (brotli.ReadByte() != -1)
				throw new InvalidDataException("The cached frame block has unexpected trailing data.");
			return rawFrames;
		}

		static void ValidateEntry(VideoReviewFeatureCacheEntry entry) {
			ArgumentNullException.ThrowIfNull(entry.Identity);
			ArgumentNullException.ThrowIfNull(entry.GrayFrames);
			ArgumentNullException.ThrowIfNull(entry.ContactSheetJpeg);
			if (entry.GrayFrames.Count != FrameCount)
				throw new ArgumentException($"Exactly {FrameCount} gray frames are required.", nameof(entry));
			if (entry.GrayFrames.Any(frame => frame == null || frame.Length != FrameByteLength))
				throw new ArgumentException(
					$"Every gray frame must contain exactly {FrameByteLength} bytes.", nameof(entry));
			if (entry.ContactSheetJpeg.Length > MaxContactSheetByteLength || !IsJpeg(entry.ContactSheetJpeg))
				throw new ArgumentException("The contact sheet must contain a valid JPEG byte stream.", nameof(entry));
			if (StrictUtf8.GetByteCount(entry.Identity.NormalizedPath) > MaxPathByteLength)
				throw new ArgumentException("The normalized video path is too long.", nameof(entry));
		}

		static bool IsJpeg(byte[] bytes) => bytes.Length >= 4 &&
			bytes[0] == 0xff && bytes[1] == 0xd8 &&
			bytes[^2] == 0xff && bytes[^1] == 0xd9;

		static bool IsCacheMissException(Exception ex) => ex is IOException or
			UnauthorizedAccessException or InvalidDataException or EndOfStreamException or
			DecoderFallbackException or ArgumentException or OverflowException or CryptographicException;

		static int RawFrameByteLength => FrameCount * FrameByteLength;
		static int MaxCompressedFrameByteLength => RawFrameByteLength + 64 * 1024;
		static int MinimumCacheByteLength => Magic.Length + 8 * sizeof(int) + 2 * sizeof(long) + ChecksumLength;
		static long MaximumCacheByteLength =>
			(long)MinimumCacheByteLength + MaxPathByteLength + MaxCompressedFrameByteLength +
			MaxContactSheetByteLength;
	}
}
