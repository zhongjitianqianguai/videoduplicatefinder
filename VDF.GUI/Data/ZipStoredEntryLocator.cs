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

using System;
using System.IO;

namespace VDF.GUI.Data {
	internal readonly record struct ZipStoredEntryLocation(
		long DataOffset,
		long Length,
		long CompressedLength,
		uint Crc32);

	internal static class ZipStoredEntryLocator {
		const uint EndOfCentralDirectorySignature = 0x06054b50;
		const uint Zip64EndOfCentralDirectorySignature = 0x06064b50;
		const uint Zip64LocatorSignature = 0x07064b50;
		const uint CentralDirectoryHeaderSignature = 0x02014b50;
		const uint LocalFileHeaderSignature = 0x04034b50;
		const uint DataDescriptorSignature = 0x08074b50;
		const uint Zip64ExtraFieldId = 0x0001;

		const int EndOfCentralDirectorySize = 22;
		const int EndOfCentralDirectorySearchSize = EndOfCentralDirectorySize + ushort.MaxValue;
		const int Zip64LocatorSize = 20;
		const int CentralDirectoryHeaderSize = 46;
		const int LocalFileHeaderSize = 30;
		const int MaxZip64RecordSize = 1024 * 1024;
		const long MaxCentralDirectorySize = 256L * 1024 * 1024;
		const ulong MaxCentralDirectoryEntries = 1_000_000;
		const ushort AllowedGeneralPurposeFlags = 0x0808;

		readonly record struct DirectoryLocation(
			long ArchiveBaseOffset,
			long CentralDirectoryOffset,
			long CentralDirectoryEnd,
			ulong EntryCount);

		readonly record struct CentralEntry(
			long LocalHeaderOffset,
			long Length,
			long CompressedLength,
			uint Crc32,
			ushort Flags,
			bool Zip64Sizes);

		internal static bool TryFindStoredEntry(
			Stream archive,
			string entryName,
			out ZipStoredEntryLocation entry) {
			entry = default;
			if (archive == null || entryName is not ("scan.json" or "thumbs.pack"))
				return false;

			long originalPosition;
			try {
				if (!archive.CanRead || !archive.CanSeek)
					return false;
				originalPosition = archive.Position;
			}
			catch (Exception) {
				return false;
			}

			bool success = false;
			ZipStoredEntryLocation found = default;
			try {
				if (archive.Length < EndOfCentralDirectorySize ||
					!TryReadDirectoryLocation(archive, out var directory) ||
					!TryFindCentralEntry(archive, directory, entryName, out var centralEntry) ||
					!TryValidateLocalEntry(archive, directory, centralEntry, entryName, out found))
					return false;
				success = true;
			}
			catch (Exception) {
				success = false;
			}
			finally {
				try {
					archive.Position = originalPosition;
				}
				catch (Exception) {
					success = false;
				}
			}

			if (!success)
				return false;
			entry = found;
			return true;
		}

		static bool TryReadDirectoryLocation(Stream archive, out DirectoryLocation directory) {
			directory = default;
			long archiveLength = archive.Length;
			int tailLength = (int)Math.Min(archiveLength, EndOfCentralDirectorySearchSize);
			long tailOffset = archiveLength - tailLength;
			var tail = new byte[tailLength];
			if (!TryReadAt(archive, tailOffset, tail))
				return false;

			int candidate = -1;
			for (int i = 0; i <= tailLength - EndOfCentralDirectorySize; i++) {
				if (ReadUInt32(tail, i) != EndOfCentralDirectorySignature)
					continue;
				ushort commentLength = ReadUInt16(tail, i + 20);
				if (i + EndOfCentralDirectorySize + commentLength != tailLength)
					continue;
				if (candidate >= 0)
					return false;
				candidate = i;
			}
			if (candidate < 0)
				return false;

			long eocdOffset = tailOffset + candidate;
			ushort diskNumber = ReadUInt16(tail, candidate + 4);
			ushort centralDirectoryDisk = ReadUInt16(tail, candidate + 6);
			ushort diskEntryCount = ReadUInt16(tail, candidate + 8);
			ushort totalEntryCount = ReadUInt16(tail, candidate + 10);
			uint centralDirectorySize32 = ReadUInt32(tail, candidate + 12);
			uint centralDirectoryOffset32 = ReadUInt32(tail, candidate + 16);
			if (diskNumber != 0 || centralDirectoryDisk != 0)
				return false;

			bool hasZip64Sentinel =
				diskEntryCount == ushort.MaxValue ||
				totalEntryCount == ushort.MaxValue ||
				centralDirectorySize32 == uint.MaxValue ||
				centralDirectoryOffset32 == uint.MaxValue;

			Span<byte> locator = stackalloc byte[Zip64LocatorSize];
			bool hasZip64Locator =
				eocdOffset >= Zip64LocatorSize &&
				TryReadAt(archive, eocdOffset - Zip64LocatorSize, locator) &&
				ReadUInt32(locator, 0) == Zip64LocatorSignature;
			if (hasZip64Sentinel && !hasZip64Locator)
				return false;

			if (hasZip64Locator)
				return TryReadZip64DirectoryLocation(
					archive,
					eocdOffset,
					locator,
					diskEntryCount,
					totalEntryCount,
					centralDirectorySize32,
					centralDirectoryOffset32,
					out directory);

			if (diskEntryCount != totalEntryCount)
				return false;
			long centralDirectorySize = centralDirectorySize32;
			long centralDirectoryStart = eocdOffset - centralDirectorySize;
			long archiveBaseOffset = centralDirectoryStart - centralDirectoryOffset32;
			if (centralDirectoryStart < 0 ||
				archiveBaseOffset < 0 ||
				centralDirectorySize > MaxCentralDirectorySize ||
				!IsDirectoryWithinLimits(totalEntryCount, centralDirectorySize))
				return false;

			directory = new DirectoryLocation(
				archiveBaseOffset,
				centralDirectoryStart,
				eocdOffset,
				totalEntryCount);
			return true;
		}

		static bool TryReadZip64DirectoryLocation(
			Stream archive,
			long eocdOffset,
			ReadOnlySpan<byte> locator,
			ushort diskEntryCount32,
			ushort totalEntryCount32,
			uint centralDirectorySize32,
			uint centralDirectoryOffset32,
			out DirectoryLocation directory) {
			directory = default;
			if (ReadUInt32(locator, 4) != 0 || ReadUInt32(locator, 16) != 1)
				return false;

			long locatorOffset = eocdOffset - Zip64LocatorSize;
			int searchLength = (int)Math.Min(
				locatorOffset,
				(long)MaxZip64RecordSize + 12);
			if (searchLength < 56)
				return false;

			long searchOffset = locatorOffset - searchLength;
			var records = new byte[searchLength];
			if (!TryReadAt(archive, searchOffset, records))
				return false;

			long zip64RecordOffset = -1;
			ulong zip64RecordLength = 0;
			for (int i = 0; i <= records.Length - 12; i++) {
				if (ReadUInt32(records, i) != Zip64EndOfCentralDirectorySignature)
					continue;
				ulong recordLength = ReadUInt64(records, i + 4);
				long physicalOffset = searchOffset + i;
				if (recordLength < 44 ||
					recordLength > MaxZip64RecordSize ||
					(ulong)(locatorOffset - physicalOffset - 12) != recordLength)
					continue;
				if (zip64RecordOffset >= 0)
					return false;
				zip64RecordOffset = physicalOffset;
				zip64RecordLength = recordLength;
			}
			if (zip64RecordOffset < 0 ||
				zip64RecordLength > int.MaxValue - 12 ||
				zip64RecordOffset + 12 + (long)zip64RecordLength != locatorOffset)
				return false;

			Span<byte> zip64 = stackalloc byte[56];
			if (!TryReadAt(archive, zip64RecordOffset, zip64) ||
				ReadUInt32(zip64, 0) != Zip64EndOfCentralDirectorySignature ||
				ReadUInt64(zip64, 4) != zip64RecordLength)
				return false;

			uint diskNumber = ReadUInt32(zip64, 16);
			uint centralDirectoryDisk = ReadUInt32(zip64, 20);
			ulong diskEntryCount = ReadUInt64(zip64, 24);
			ulong totalEntryCount = ReadUInt64(zip64, 32);
			ulong centralDirectorySize = ReadUInt64(zip64, 40);
			ulong centralDirectoryOffset = ReadUInt64(zip64, 48);
			if (diskNumber != 0 ||
				centralDirectoryDisk != 0 ||
				diskEntryCount != totalEntryCount ||
				diskEntryCount32 != ushort.MaxValue && diskEntryCount32 != diskEntryCount ||
				totalEntryCount32 != ushort.MaxValue && totalEntryCount32 != totalEntryCount ||
				centralDirectorySize32 != uint.MaxValue && centralDirectorySize32 != centralDirectorySize ||
				centralDirectoryOffset32 != uint.MaxValue && centralDirectoryOffset32 != centralDirectoryOffset)
				return false;

			ulong recordedZip64Offset = ReadUInt64(locator, 8);
			if (recordedZip64Offset > long.MaxValue ||
				centralDirectorySize > long.MaxValue ||
				centralDirectoryOffset > long.MaxValue)
				return false;
			long archiveBaseOffset = zip64RecordOffset - (long)recordedZip64Offset;
			if (archiveBaseOffset < 0 ||
				centralDirectoryOffset > (ulong)(long.MaxValue - archiveBaseOffset))
				return false;
			long centralDirectoryStart = archiveBaseOffset + (long)centralDirectoryOffset;
			long centralDirectoryEnd = zip64RecordOffset;
			if (centralDirectoryStart < archiveBaseOffset ||
				centralDirectoryEnd - centralDirectoryStart != (long)centralDirectorySize ||
				centralDirectorySize > MaxCentralDirectorySize ||
				!IsDirectoryWithinLimits(totalEntryCount, (long)centralDirectorySize))
				return false;

			directory = new DirectoryLocation(
				archiveBaseOffset,
				centralDirectoryStart,
				centralDirectoryEnd,
				totalEntryCount);
			return true;
		}

		static bool IsDirectoryWithinLimits(ulong entryCount, long size) =>
			entryCount <= MaxCentralDirectoryEntries &&
			size >= 0 &&
			entryCount <= (ulong)(size / CentralDirectoryHeaderSize);

		static bool TryFindCentralEntry(
			Stream archive,
			DirectoryLocation directory,
			string entryName,
			out CentralEntry entry) {
			entry = default;
			long position = directory.CentralDirectoryOffset;
			Span<byte> header = stackalloc byte[CentralDirectoryHeaderSize];
			Span<byte> name = stackalloc byte[entryName.Length];
			bool found = false;
			CentralEntry candidate = default;

			for (ulong i = 0; i < directory.EntryCount; i++) {
				if (position > directory.CentralDirectoryEnd - CentralDirectoryHeaderSize ||
					!TryReadAt(archive, position, header) ||
					ReadUInt32(header, 0) != CentralDirectoryHeaderSignature)
					return false;

				ushort flags = ReadUInt16(header, 8);
				ushort method = ReadUInt16(header, 10);
				uint crc32 = ReadUInt32(header, 16);
				uint compressedLength32 = ReadUInt32(header, 20);
				uint length32 = ReadUInt32(header, 24);
				ushort nameLength = ReadUInt16(header, 28);
				ushort extraLength = ReadUInt16(header, 30);
				ushort commentLength = ReadUInt16(header, 32);
				ushort diskNumberStart16 = ReadUInt16(header, 34);
				uint localHeaderOffset32 = ReadUInt32(header, 42);

				long nameOffset = position + CentralDirectoryHeaderSize;
				long extraOffset = nameOffset + nameLength;
				long commentOffset = extraOffset + extraLength;
				long nextPosition = commentOffset + commentLength;
				if (nextPosition < position || nextPosition > directory.CentralDirectoryEnd)
					return false;

				bool matchesName = false;
				if (nameLength == entryName.Length) {
					if (!TryReadAt(archive, nameOffset, name[..nameLength]))
						return false;
					matchesName = IsExactName(name[..nameLength], entryName);
				}

				if (matchesName) {
					if (found ||
						method != 0 ||
						(flags & ~AllowedGeneralPurposeFlags) != 0 ||
						compressedLength32 != uint.MaxValue && length32 != uint.MaxValue &&
							compressedLength32 != length32)
						return false;

					bool needsZip64Length = length32 == uint.MaxValue;
					bool needsZip64CompressedLength = compressedLength32 == uint.MaxValue;
					bool needsZip64Offset = localHeaderOffset32 == uint.MaxValue;
					bool needsZip64Disk = diskNumberStart16 == ushort.MaxValue;
					if (!TryReadCentralZip64Extra(
						archive,
						extraOffset,
						extraLength,
						needsZip64Length,
						needsZip64CompressedLength,
						needsZip64Offset,
						needsZip64Disk,
						out ulong length64,
						out ulong compressedLength64,
						out ulong localHeaderOffset64,
						out uint diskNumberStart32))
						return false;

					ulong length = needsZip64Length ? length64 : length32;
					ulong compressedLength = needsZip64CompressedLength
						? compressedLength64
						: compressedLength32;
					ulong localHeaderOffset = needsZip64Offset
						? localHeaderOffset64
						: localHeaderOffset32;
					uint diskNumberStart = needsZip64Disk ? diskNumberStart32 : diskNumberStart16;
					if (diskNumberStart != 0 ||
						length > long.MaxValue ||
						compressedLength > long.MaxValue ||
						localHeaderOffset > long.MaxValue ||
						length != compressedLength ||
						localHeaderOffset > (ulong)(directory.CentralDirectoryOffset - directory.ArchiveBaseOffset))
						return false;

					long absoluteLocalHeaderOffset = directory.ArchiveBaseOffset + (long)localHeaderOffset;
					if (absoluteLocalHeaderOffset >= directory.CentralDirectoryOffset)
						return false;

					candidate = new CentralEntry(
						absoluteLocalHeaderOffset,
						(long)length,
						(long)compressedLength,
						crc32,
						flags,
						needsZip64Length || needsZip64CompressedLength);
					found = true;
				}

				position = nextPosition;
			}

			if (position != directory.CentralDirectoryEnd || !found)
				return false;
			entry = candidate;
			return true;
		}

		static bool TryReadCentralZip64Extra(
			Stream archive,
			long extraOffset,
			ushort extraLength,
			bool needsLength,
			bool needsCompressedLength,
			bool needsLocalHeaderOffset,
			bool needsDiskNumber,
			out ulong length,
			out ulong compressedLength,
			out ulong localHeaderOffset,
			out uint diskNumber) {
			length = 0;
			compressedLength = 0;
			localHeaderOffset = 0;
			diskNumber = 0;
			int requiredPayloadLength =
				(needsLength ? 8 : 0) +
				(needsCompressedLength ? 8 : 0) +
				(needsLocalHeaderOffset ? 8 : 0) +
				(needsDiskNumber ? 4 : 0);
			long position = extraOffset;
			long end = extraOffset + extraLength;
			bool foundZip64 = false;
			Span<byte> fieldHeader = stackalloc byte[4];
			Span<byte> value = stackalloc byte[8];

			while (position < end) {
				if (end - position < 4 || !TryReadAt(archive, position, fieldHeader))
					return false;
				ushort fieldId = ReadUInt16(fieldHeader, 0);
				ushort fieldLength = ReadUInt16(fieldHeader, 2);
				long payloadOffset = position + 4;
				long next = payloadOffset + fieldLength;
				if (next < payloadOffset || next > end)
					return false;

				if (fieldId == Zip64ExtraFieldId) {
					if (foundZip64 || fieldLength != requiredPayloadLength)
						return false;
					foundZip64 = true;
					long valueOffset = payloadOffset;
					if (needsLength) {
						if (!TryReadAt(archive, valueOffset, value))
							return false;
						length = ReadUInt64(value, 0);
						valueOffset += 8;
					}
					if (needsCompressedLength) {
						if (!TryReadAt(archive, valueOffset, value))
							return false;
						compressedLength = ReadUInt64(value, 0);
						valueOffset += 8;
					}
					if (needsLocalHeaderOffset) {
						if (!TryReadAt(archive, valueOffset, value))
							return false;
						localHeaderOffset = ReadUInt64(value, 0);
						valueOffset += 8;
					}
					if (needsDiskNumber) {
						if (!TryReadAt(archive, valueOffset, value[..4]))
							return false;
						diskNumber = ReadUInt32(value, 0);
					}
				}
				position = next;
			}
			return requiredPayloadLength == 0 || foundZip64;
		}

		static bool TryValidateLocalEntry(
			Stream archive,
			DirectoryLocation directory,
			CentralEntry central,
			string entryName,
			out ZipStoredEntryLocation entry) {
			entry = default;
			Span<byte> header = stackalloc byte[LocalFileHeaderSize];
			if (!TryReadAt(archive, central.LocalHeaderOffset, header) ||
				ReadUInt32(header, 0) != LocalFileHeaderSignature)
				return false;

			ushort flags = ReadUInt16(header, 6);
			ushort method = ReadUInt16(header, 8);
			uint crc32 = ReadUInt32(header, 14);
			uint compressedLength32 = ReadUInt32(header, 18);
			uint length32 = ReadUInt32(header, 22);
			ushort nameLength = ReadUInt16(header, 26);
			ushort extraLength = ReadUInt16(header, 28);
			if (flags != central.Flags ||
				method != 0 ||
				(flags & ~AllowedGeneralPurposeFlags) != 0 ||
				nameLength != entryName.Length)
				return false;

			long nameOffset = central.LocalHeaderOffset + LocalFileHeaderSize;
			long extraOffset = nameOffset + nameLength;
			long dataOffset = extraOffset + extraLength;
			if (dataOffset < extraOffset ||
				dataOffset > directory.CentralDirectoryOffset)
				return false;

			Span<byte> name = stackalloc byte[entryName.Length];
			if (!TryReadAt(archive, nameOffset, name[..nameLength]) ||
				!IsExactName(name[..nameLength], entryName))
				return false;

			bool hasDescriptor = (flags & 0x0008) != 0;
			bool needsZip64Length = length32 == uint.MaxValue;
			bool needsZip64CompressedLength = compressedLength32 == uint.MaxValue;
			if (!TryReadLocalZip64Extra(
				archive,
				extraOffset,
				extraLength,
				needsZip64Length,
				needsZip64CompressedLength,
				out ulong length64,
				out ulong compressedLength64))
				return false;

			ulong localLength = needsZip64Length ? length64 : length32;
			ulong localCompressedLength = needsZip64CompressedLength
				? compressedLength64
				: compressedLength32;
			if (hasDescriptor) {
				if (crc32 != 0 && crc32 != central.Crc32 ||
					!IsUnknownOrMatching(localLength, central.Length) ||
					!IsUnknownOrMatching(localCompressedLength, central.CompressedLength))
					return false;
			}
			else if (crc32 != central.Crc32 ||
				localLength != (ulong)central.Length ||
				localCompressedLength != (ulong)central.CompressedLength)
				return false;

			long dataEnd;
			try {
				dataEnd = checked(dataOffset + central.CompressedLength);
			}
			catch (OverflowException) {
				return false;
			}
			if (dataEnd > directory.CentralDirectoryOffset)
				return false;

			if (hasDescriptor &&
				!TryValidateDataDescriptor(
					archive,
					dataEnd,
					directory.CentralDirectoryOffset,
					central,
					central.Zip64Sizes || needsZip64Length || needsZip64CompressedLength))
				return false;

			entry = new ZipStoredEntryLocation(
				dataOffset,
				central.Length,
				central.CompressedLength,
				central.Crc32);
			return true;
		}

		static bool IsUnknownOrMatching(ulong localValue, long centralValue) =>
			localValue == 0 || localValue == (ulong)centralValue;

		static bool TryReadLocalZip64Extra(
			Stream archive,
			long extraOffset,
			ushort extraLength,
			bool needsLength,
			bool needsCompressedLength,
			out ulong length,
			out ulong compressedLength) {
			length = 0;
			compressedLength = 0;
			int requiredPayloadLength = (needsLength ? 8 : 0) + (needsCompressedLength ? 8 : 0);
			long position = extraOffset;
			long end = extraOffset + extraLength;
			bool foundZip64 = false;
			Span<byte> fieldHeader = stackalloc byte[4];
			Span<byte> value = stackalloc byte[8];

			while (position < end) {
				if (end - position < 4 || !TryReadAt(archive, position, fieldHeader))
					return false;
				ushort fieldId = ReadUInt16(fieldHeader, 0);
				ushort fieldLength = ReadUInt16(fieldHeader, 2);
				long payloadOffset = position + 4;
				long next = payloadOffset + fieldLength;
				if (next < payloadOffset || next > end)
					return false;

				if (fieldId == Zip64ExtraFieldId) {
					if (foundZip64 || fieldLength != requiredPayloadLength)
						return false;
					foundZip64 = true;
					long valueOffset = payloadOffset;
					if (needsLength) {
						if (!TryReadAt(archive, valueOffset, value))
							return false;
						length = ReadUInt64(value, 0);
						valueOffset += 8;
					}
					if (needsCompressedLength) {
						if (!TryReadAt(archive, valueOffset, value))
							return false;
						compressedLength = ReadUInt64(value, 0);
					}
				}
				position = next;
			}
			return requiredPayloadLength == 0 || foundZip64;
		}

		static bool TryValidateDataDescriptor(
			Stream archive,
			long descriptorOffset,
			long maximumOffset,
			CentralEntry central,
			bool zip64) {
			Span<byte> descriptor = stackalloc byte[24];
			bool withoutSignature = MatchesDescriptor(
				archive,
				descriptorOffset,
				maximumOffset,
				central,
				zip64,
				hasSignature: false,
				descriptor,
				out _);
			bool withSignature = MatchesDescriptor(
				archive,
				descriptorOffset,
				maximumOffset,
				central,
				zip64,
				hasSignature: true,
				descriptor,
				out _);
			return withoutSignature != withSignature;
		}

		static bool MatchesDescriptor(
			Stream archive,
			long descriptorOffset,
			long maximumOffset,
			CentralEntry central,
			bool zip64,
			bool hasSignature,
			Span<byte> buffer,
			out long descriptorEnd) {
			descriptorEnd = 0;
			int dataLength = zip64 ? 20 : 12;
			long start = descriptorOffset + (hasSignature ? 4 : 0);
			long end = start + dataLength;
			if (start < descriptorOffset ||
				end < start ||
				end > maximumOffset ||
				!TryReadAt(archive, descriptorOffset, hasSignature ? buffer[..(dataLength + 4)] : buffer[..dataLength]))
				return false;
			if (hasSignature && ReadUInt32(buffer, 0) != DataDescriptorSignature)
				return false;

			int crcOffset = hasSignature ? 4 : 0;
			if (ReadUInt32(buffer, crcOffset) != central.Crc32)
				return false;
			bool sizesMatch = zip64
				? ReadUInt64(buffer, crcOffset + 4) == (ulong)central.CompressedLength &&
					ReadUInt64(buffer, crcOffset + 12) == (ulong)central.Length
				: central.CompressedLength <= uint.MaxValue &&
					central.Length <= uint.MaxValue &&
					ReadUInt32(buffer, crcOffset + 4) == (uint)central.CompressedLength &&
					ReadUInt32(buffer, crcOffset + 8) == (uint)central.Length;
			if (!sizesMatch)
				return false;
			descriptorEnd = end;
			return true;
		}

		static bool IsExactName(ReadOnlySpan<byte> name, string entryName) {
			ReadOnlySpan<byte> expected = entryName == "scan.json"
				? "scan.json"u8
				: "thumbs.pack"u8;
			return name.SequenceEqual(expected);
		}

		static bool TryReadAt(Stream stream, long offset, Span<byte> buffer) {
			if (offset < 0 || offset > stream.Length - buffer.Length)
				return false;
			stream.Position = offset;
			stream.ReadExactly(buffer);
			return true;
		}

		static bool TryReadAt(Stream stream, long offset, byte[] buffer) =>
			TryReadAt(stream, offset, buffer.AsSpan());

		static ushort ReadUInt16(ReadOnlySpan<byte> bytes, int offset) =>
			(ushort)(bytes[offset] | bytes[offset + 1] << 8);

		static uint ReadUInt32(ReadOnlySpan<byte> bytes, int offset) =>
			(uint)(
				bytes[offset] |
				bytes[offset + 1] << 8 |
				bytes[offset + 2] << 16 |
				bytes[offset + 3] << 24);

		static ulong ReadUInt64(ReadOnlySpan<byte> bytes, int offset) =>
			ReadUInt32(bytes, offset) | (ulong)ReadUInt32(bytes, offset + 4) << 32;
	}
}
