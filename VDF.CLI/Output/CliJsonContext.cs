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

using System.Text.Json.Serialization;
using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.CLI.Output {
	/// <summary>
	/// Minimal shape of one item in a GUI scan-results package. Thumbnail data stays
	/// in the ZIP's pack files; the CLI only needs the duplicate metadata.
	/// </summary>
	public sealed class GuiScanResultItem {
		public DuplicateItem? ItemInfo { get; set; }
		public string? ThumbnailKey { get; set; }
		public bool Checked { get; set; }
	}

	internal readonly record struct GroupQueryItem(Guid GroupId, bool IsImage, float Similarity, string? Path);
	internal readonly record struct GroupQueryRow(GroupQueryItem? ItemInfo, string? ThumbnailKey);

	/// <summary>One entry in the GUI thumbnail pack index.</summary>
	public sealed class ThumbnailPackIndexEntry {
		public long Item1 { get; set; }
		public int Item2 { get; set; }
	}

	/// <summary>Compact metadata used by the results group-list view.</summary>
	public sealed class ScanResultGroupSummary {
		public Guid GroupId { get; set; }
		public int ItemCount { get; set; }
		public int VideoCount { get; set; }
		public int ImageCount { get; set; }
		public int ThumbnailCount { get; set; }
		public float MinimumSimilarity { get; set; }
		public double AverageSimilarity { get; set; }
		public float MaximumSimilarity { get; set; }
	}

	/// <summary>Manifest written next to thumbnails extracted from one result group.</summary>
	public sealed class ExtractedThumbnailManifest {
		public required string SourcePackage { get; set; }
		public Guid GroupId { get; set; }
		public DateTimeOffset ExtractedAtUtc { get; set; }
		public List<ExtractedThumbnailItem> Items { get; set; } = new();
	}

	public sealed class ExtractedThumbnailItem {
		public int Number { get; set; }
		public required string SourcePath { get; set; }
		public float Similarity { get; set; }
		public bool IsImage { get; set; }
		public bool Checked { get; set; }
		public string? ThumbnailKey { get; set; }
		public string? ThumbnailFile { get; set; }
	}

	/// <summary>Versioned envelope stored as scan.json in GUI result ZIP files.</summary>
	public sealed class GuiScanResultsEnvelope {
		[JsonPropertyName("version")]
		public int Version { get; set; }

		[JsonPropertyName("items")]
		public List<GuiScanResultItem> Items { get; set; } = new();
	}

	/// <summary>One durable pair-analysis record used to resume long media audits.</summary>
	public sealed class AiUpscaleCheckpointEntry {
		public string PathA { get; set; } = string.Empty;
		public string PathB { get; set; } = string.Empty;
		public AiUpscaleDetectionResult Result { get; set; } = new();
	}

	/// <summary>
	/// Group shape written by the JSON results output and read back by the
	/// 'mark' command. One shared type keeps the two sides in lockstep.
	/// </summary>
	public sealed class DuplicateGroup {
		public Guid GroupId { get; set; }
		public List<DuplicateItem> Items { get; set; } = new();
	}

	/// <summary>
	/// Source-generated JSON metadata for the CLI's results format. Replaces
	/// reflection-based serialization (and the non-generic JsonStringEnumConverter)
	/// so the CLI can be published with Native AOT.
	/// </summary>
	[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true, PropertyNameCaseInsensitive = true)]
	[JsonSerializable(typeof(List<DuplicateGroup>))]
	[JsonSerializable(typeof(GuiScanResultsEnvelope))]
	[JsonSerializable(typeof(List<GuiScanResultItem>))]
	[JsonSerializable(typeof(GroupQueryRow))]
	[JsonSerializable(typeof(Dictionary<string, ThumbnailPackIndexEntry>))]
	[JsonSerializable(typeof(List<ScanResultGroupSummary>))]
	[JsonSerializable(typeof(ExtractedThumbnailManifest))]
	[JsonSerializable(typeof(AiUpscaleDetectionResult))]
	[JsonSerializable(typeof(AiUpscaleCheckpointEntry))]
	[JsonSerializable(typeof(DeepReviewManifest))]
	[JsonSerializable(typeof(DeepReviewFileRecord))]
	[JsonSerializable(typeof(DeepReviewPairRecord))]
	[JsonSerializable(typeof(LongTermReviewQueueEntry))]
	[JsonSerializable(typeof(VideoPairReviewResult))]
	internal partial class CliJsonContext : JsonSerializerContext { }

	/// <summary>
	/// Source-generated metadata for packages consumed by the desktop GUI. The GUI
	/// uses System.Text.Json's default numeric enum representation, so this context
	/// intentionally does not enable the CLI's string enum converter.
	/// </summary>
	[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
	[JsonSerializable(typeof(GuiScanResultsEnvelope))]
	internal partial class GuiPackageJsonContext : JsonSerializerContext { }

	/// <summary>Compact records for append-only audit checkpoints.</summary>
	[JsonSourceGenerationOptions(WriteIndented = false, UseStringEnumConverter = true, PropertyNameCaseInsensitive = true)]
	[JsonSerializable(typeof(AiUpscaleCheckpointEntry))]
	[JsonSerializable(typeof(DeepReviewFileRecord))]
	[JsonSerializable(typeof(DeepReviewPairRecord))]
	[JsonSerializable(typeof(LongTermReviewQueueEntry))]
	internal partial class CheckpointJsonContext : JsonSerializerContext { }
}
