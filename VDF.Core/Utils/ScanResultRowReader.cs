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
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace VDF.GUI.Data {
	internal static class ScanResultRowReader {
		internal static IEnumerable<byte[]> ReadRows(Stream source, CancellationToken cancellationToken = default) {
			ValidateSource(source);
			return EnumerateBytes(source, cancellationToken);
		}

		internal static IEnumerable<ScanResultRow> ReadRowsWithOffsets(Stream source, CancellationToken cancellationToken = default, Action<int>? onVersion = null) {
			ValidateSource(source);
			return EnumerateRows(source, cancellationToken, onVersion);
		}

		private static void ValidateSource(Stream source) {
			ArgumentNullException.ThrowIfNull(source);
			if (!source.CanRead) throw new ArgumentException("The scan result stream must be readable.", nameof(source));
		}

		private static IEnumerable<byte[]> EnumerateBytes(Stream source, CancellationToken cancellationToken) {
			foreach (var row in EnumerateRows(source, cancellationToken))
				yield return row.Payload;
		}

		private static IEnumerable<ScanResultRow> EnumerateRows(Stream source, CancellationToken cancellationToken, Action<int>? onVersion = null) {
			var parser = new StreamingJsonParser(source, cancellationToken, onVersion);
			if (!parser.TryReadToken(false, out var root)) throw new JsonException("The scan result JSON is empty.");

			if (root.Type == JsonTokenType.StartArray) {
				while (true) {
					cancellationToken.ThrowIfCancellationRequested();
					if (!parser.TryReadToken(true, out var item)) throw new JsonException("The scan result array is incomplete.");
					if (item.Type == JsonTokenType.EndArray) break;
					yield return parser.ReadCurrentRow(item.Type);
				}
				parser.EnsureEndOfDocument();
				yield break;
			}

			if (root.Type != JsonTokenType.StartObject) throw new JsonException("The scan result JSON must be a root array or an object envelope.");

			var itemsFound = false;
			while (true) {
				cancellationToken.ThrowIfCancellationRequested();
				if (!parser.TryReadToken(false, out var property)) throw new JsonException("The scan result envelope is incomplete.");
				if (property.Type == JsonTokenType.EndObject) break;
				if (property.Type != JsonTokenType.PropertyName) throw new JsonException("The scan result envelope contains an invalid property.");

				if (!parser.TryReadToken(false, out var value)) throw new JsonException("The scan result envelope property has no value.");
				if (!property.IsItemsProperty) {
					parser.SkipValue(value.Type);
					continue;
				}

				if (itemsFound) throw new JsonException("The scan result envelope contains more than one items array.");
				itemsFound = true;
				if (value.Type != JsonTokenType.StartArray) throw new JsonException("The scan result envelope items property must be an array.");

				while (true) {
					cancellationToken.ThrowIfCancellationRequested();
					if (!parser.TryReadToken(true, out var item)) throw new JsonException("The scan result items array is incomplete.");
					if (item.Type == JsonTokenType.EndArray) break;
					yield return parser.ReadCurrentRow(item.Type);
				}
			}

			if (!itemsFound) throw new JsonException("The scan result envelope has no items array.");
			parser.EnsureEndOfDocument();
		}

		private sealed class StreamingJsonParser {
			private const int InitialBufferSize = 64 * 1024;
			private readonly Stream _source;
			private readonly CancellationToken _cancellationToken;
			private readonly JsonReaderState _initialState;
			private JsonReaderState _state;
			private byte[] _input = new byte[InitialBufferSize];
			private int _inputLength;
			private int _inputOffset;
			private long _bufferBaseOffset;
			private bool _isFinalBlock;
			private bool _initialPrefixChecked;
			private RowBuffer? _currentRow;
			private long _currentRowOffset;
			private ScanResultRow? _completeRow;

			readonly Action<int>? onVersion;
			bool readingVersion;

			internal StreamingJsonParser(Stream source, CancellationToken cancellationToken, Action<int>? onVersion) {
				this.onVersion = onVersion;
				_source = source;
				_cancellationToken = cancellationToken;
				_initialState = new JsonReaderState(new JsonReaderOptions {
					AllowTrailingCommas = false,
					CommentHandling = JsonCommentHandling.Disallow,
					MaxDepth = 64
				});
				_state = _initialState;
			}

			internal bool TryReadToken(bool captureNextArrayValue, out ParsedToken token) {
				if (!_initialPrefixChecked) ReadInitialPrefix();

				while (true) {
					_cancellationToken.ThrowIfCancellationRequested();
					var input = _input.AsSpan(_inputOffset, _inputLength - _inputOffset);
					var reader = new Utf8JsonReader(input, _isFinalBlock, _state);
					if (reader.Read()) {
						var bytesConsumed = checked((int)reader.BytesConsumed);
						var tokenStart = checked((int)reader.TokenStartIndex);
						var tokenType = reader.TokenType;
						// Most rows fit entirely in this buffer. TrySkip validates the
						// full value without rebuilding a reader and appending bytes for
						// every token. If split, the reader stays at the opening token.
						if (captureNextArrayValue && IsContainerStart(tokenType) && reader.TrySkip()) {
							bytesConsumed = checked((int)reader.BytesConsumed);
							_completeRow = new ScanResultRow(checked(_bufferBaseOffset + _inputOffset + tokenStart),
								input[tokenStart..bytesConsumed].ToArray());
							_state = reader.CurrentState;
							_inputOffset += bytesConsumed;
							token = new ParsedToken(tokenType, false);
							return true;
						}
						var isItemsProperty = tokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 1 && IsItemsProperty(ref reader);
						if (onVersion != null && reader.CurrentDepth == 1) {
							if (readingVersion) {
								if (tokenType != JsonTokenType.Number || !reader.TryGetInt32(out int version))
									throw new JsonException("Invalid scan result format version.");
								onVersion(version);
								readingVersion = false;
							}
							else if (tokenType == JsonTokenType.PropertyName && !isItemsProperty)
								readingVersion = string.Equals(reader.GetString(), "version", StringComparison.OrdinalIgnoreCase);
						}
						var nextState = reader.CurrentState;

						if (_currentRow is not null) _currentRow.Append(input[..bytesConsumed]);
						else if (captureNextArrayValue && tokenType != JsonTokenType.EndArray) {
							_currentRow = new RowBuffer();
							_currentRowOffset = checked(_bufferBaseOffset + _inputOffset + tokenStart);
							_currentRow.Append(input[tokenStart..bytesConsumed]);
						}

						_state = nextState;
						_inputOffset += bytesConsumed;
						token = new ParsedToken(tokenType, isItemsProperty);
						return true;
					}

					var consumedWithoutToken = checked((int)reader.BytesConsumed);
					var stateWithoutToken = reader.CurrentState;
					if (_currentRow is not null) _currentRow.Append(input[..consumedWithoutToken]);
					_state = stateWithoutToken;
					_inputOffset += consumedWithoutToken;
					if (_isFinalBlock) {
						token = default;
						return false;
					}
					FillInputBuffer();
				}
			}

			internal ScanResultRow ReadCurrentRow(JsonTokenType firstTokenType) {
				if (_completeRow is { } row) {
					_completeRow = null;
					return row;
				}
				if (_currentRow is null) throw new InvalidOperationException("No result row is being captured.");
				if (IsContainerStart(firstTokenType)) {
					var depth = 1;
					while (depth > 0) {
						_cancellationToken.ThrowIfCancellationRequested();
						if (!TryReadToken(false, out var nestedToken)) throw new JsonException("A scan result row is incomplete.");
						if (IsContainerStart(nestedToken.Type)) depth++;
						else if (IsContainerEnd(nestedToken.Type)) depth--;
					}
				}
				else if (!IsScalar(firstTokenType)) {
					throw new JsonException("A scan result array contains an invalid value.");
				}

				var bytes = _currentRow.TakeBytes();
				_currentRow = null;
				return new ScanResultRow(_currentRowOffset, bytes);
			}

			internal void SkipValue(JsonTokenType firstTokenType) {
				if (!IsContainerStart(firstTokenType)) {
					if (!IsScalar(firstTokenType)) throw new JsonException("A scan result envelope property contains an invalid value.");
					return;
				}

				var depth = 1;
				while (depth > 0) {
					_cancellationToken.ThrowIfCancellationRequested();
					if (!TryReadToken(false, out var nestedToken)) throw new JsonException("A scan result envelope property is incomplete.");
					if (IsContainerStart(nestedToken.Type)) depth++;
					else if (IsContainerEnd(nestedToken.Type)) depth--;
				}
			}

			internal void EnsureEndOfDocument() {
				_cancellationToken.ThrowIfCancellationRequested();
				if (TryReadToken(false, out _)) throw new JsonException("The scan result JSON contains trailing data.");
			}

			private void ReadInitialPrefix() {
				while (_inputLength < 3 && !_isFinalBlock) {
					_cancellationToken.ThrowIfCancellationRequested();
					var bytesRead = _source.Read(_input, _inputLength, 3 - _inputLength);
					if (bytesRead == 0) _isFinalBlock = true;
					else _inputLength += bytesRead;
				}

				if (_inputLength >= 3 && _input[0] == 0xEF && _input[1] == 0xBB && _input[2] == 0xBF) {
					Buffer.BlockCopy(_input, 3, _input, 0, _inputLength - 3);
					_inputLength -= 3;
					_bufferBaseOffset = 3;
				}
				_initialPrefixChecked = true;
			}

			private void FillInputBuffer() {
				if (_inputOffset > 0) {
					var remaining = _inputLength - _inputOffset;
					_bufferBaseOffset = checked(_bufferBaseOffset + _inputOffset);
					if (remaining > 0) Buffer.BlockCopy(_input, _inputOffset, _input, 0, remaining);
					_inputLength = remaining;
					_inputOffset = 0;
				}

				if (_isFinalBlock) return;
				if (_inputLength == _input.Length) GrowInputBuffer();
				_cancellationToken.ThrowIfCancellationRequested();
				var bytesRead = _source.Read(_input, _inputLength, _input.Length - _inputLength);
				if (bytesRead == 0) _isFinalBlock = true;
				else _inputLength += bytesRead;
			}

			private void GrowInputBuffer() {
				if (_input.Length >= Array.MaxLength) throw new JsonException("A JSON token exceeds the maximum supported size.");
				var newSize = _input.Length <= Array.MaxLength / 2 ? _input.Length * 2 : Array.MaxLength;
				Array.Resize(ref _input, newSize);
			}

			private static bool IsItemsProperty(ref Utf8JsonReader reader) {
				Span<byte> candidate = stackalloc byte[5];
				for (var mask = 0; mask < 32; mask++) {
					candidate[0] = (mask & 1) == 0 ? (byte)'i' : (byte)'I';
					candidate[1] = (mask & 2) == 0 ? (byte)'t' : (byte)'T';
					candidate[2] = (mask & 4) == 0 ? (byte)'e' : (byte)'E';
					candidate[3] = (mask & 8) == 0 ? (byte)'m' : (byte)'M';
					candidate[4] = (mask & 16) == 0 ? (byte)'s' : (byte)'S';
					if (reader.ValueTextEquals(candidate)) return true;
				}
				return false;
			}

			private static bool IsContainerStart(JsonTokenType tokenType) => tokenType is JsonTokenType.StartArray or JsonTokenType.StartObject;
			private static bool IsContainerEnd(JsonTokenType tokenType) => tokenType is JsonTokenType.EndArray or JsonTokenType.EndObject;
			private static bool IsScalar(JsonTokenType tokenType) => tokenType is JsonTokenType.String or JsonTokenType.Number or JsonTokenType.True or JsonTokenType.False or JsonTokenType.Null;
		}

		private readonly struct ParsedToken {
			internal JsonTokenType Type { get; }
			internal bool IsItemsProperty { get; }

			internal ParsedToken(JsonTokenType type, bool isItemsProperty) {
				Type = type;
				IsItemsProperty = isItemsProperty;
			}
		}

		private sealed class RowBuffer {
			private byte[] _buffer = new byte[256];
			private int _length;

			internal void Append(ReadOnlySpan<byte> bytes) {
				if (bytes.IsEmpty) return;
				if (bytes.Length > Array.MaxLength - _length) throw new JsonException("A scan result row exceeds the maximum supported size.");
				var required = _length + bytes.Length;
				if (required > _buffer.Length) {
					var newSize = _buffer.Length;
					while (newSize < required) {
						newSize = newSize <= Array.MaxLength / 2 ? newSize * 2 : Array.MaxLength;
						if (newSize < required && newSize == Array.MaxLength) throw new JsonException("A scan result row exceeds the maximum supported size.");
					}
					Array.Resize(ref _buffer, newSize);
				}

				bytes.CopyTo(_buffer.AsSpan(_length));
				_length = required;
			}

			internal byte[] TakeBytes() {
				if (_length != _buffer.Length) Array.Resize(ref _buffer, _length);
				return _buffer;
			}
		}
	}

	internal readonly record struct ScanResultRow(long Offset, byte[] Payload);
}
