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
//     along with VideoDuplicateFinder.  If not, see <https://www.gnu.org/licenses/>.
// */
//

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VDF.GUI.Data {
	internal sealed record WorkerRequest {
		public string Mode { get; init; } = string.Empty;
		public string PackagePath { get; init; } = string.Empty;
		public string IndexPath { get; init; } = string.Empty;
		public string PolicyKey { get; init; } = string.Empty;
		public string[] Blacklists { get; init; } = Array.Empty<string>();
		public bool ExcludeFrames { get; init; }
		public string GroupsFile { get; init; } = string.Empty;
		public string PairsFile { get; init; } = string.Empty;
		public DiskResultQuery? Query { get; init; }
		public Dictionary<long, bool>? Checks { get; init; }
		public string[]? MissingPaths { get; init; }
		public long[]? RemovedRows { get; init; }
		public string? RankPath { get; init; }
		public ResultPackageRevision? Revision { get; init; }
		public string? AfterPath { get; init; }
		// A standalone CLI request may close stdin immediately after its single request line.
		public bool ExitOnInputClose { get; init; }
	}

	internal sealed record WorkerReply(
		string Kind,
		long Count,
		long Total,
		string? Error = null,
		string[]? Paths = null,
		string? AfterPath = null,
		ResultPreviewRow[]? PreviewRows = null);

	internal static class WorkerProtocol {
		internal static string SerializeRequest(WorkerRequest request) =>
			JsonSerializer.Serialize(request, WorkerJsonContext.Default.WorkerRequest);

		internal static WorkerRequest DeserializeRequest(string json) =>
			JsonSerializer.Deserialize(json, WorkerJsonContext.Default.WorkerRequest)
			?? throw new JsonException("Worker request was empty.");

		internal static string SerializeReply(WorkerReply reply) =>
			JsonSerializer.Serialize(reply, WorkerJsonContext.Default.WorkerReply);

		internal static WorkerReply DeserializeReply(string json) =>
			JsonSerializer.Deserialize(json, WorkerJsonContext.Default.WorkerReply)
			?? throw new JsonException("Worker reply was empty.");
	}

	[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
	[JsonSerializable(typeof(WorkerRequest))]
	[JsonSerializable(typeof(WorkerReply))]
	internal partial class WorkerJsonContext : JsonSerializerContext { }
}
