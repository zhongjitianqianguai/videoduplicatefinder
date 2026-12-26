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

using VDF.Core.Utils;

namespace VDF.CLI.Output {
	internal sealed class DeepReviewManifest {
		public int SchemaVersion { get; set; } = 2;
		public int AlgorithmVersion { get; set; }
		public string InputPackage { get; set; } = string.Empty;
		public string InputPackageSha256 { get; set; } = string.Empty;
		public string SourceBlacklistSha256 { get; set; } = string.Empty;
		public int SourceBlacklistPairs { get; set; }
		public int TotalFiles { get; set; }
		public int TotalPairs { get; set; }
		public int CompletedFiles { get; set; }
		public int UnavailableFiles { get; set; }
		public int FailedFiles { get; set; }
		public int CompletedPairs { get; set; }
		public int UnavailablePairs { get; set; }
		public int FailedPairs { get; set; }
		public int FilteredPairs { get; set; }
		public string Status { get; set; } = "running";
		public DateTimeOffset CreatedAtUtc { get; set; }
		public DateTimeOffset UpdatedAtUtc { get; set; }
	}

	internal sealed class DeepReviewFileRecord {
		public int AlgorithmVersion { get; set; }
		public string Path { get; set; } = string.Empty;
		public long FileSize { get; set; }
		public long LastWriteTimeUtcTicks { get; set; }
		public Guid GroupId { get; set; }
		public double DurationSeconds { get; set; }
		public int Width { get; set; }
		public int Height { get; set; }
		public double[] SampleTimesSeconds { get; set; } = [];
		public string CacheFile { get; set; } = string.Empty;
		public string ContactSheetFile { get; set; } = string.Empty;
		public string Status { get; set; } = string.Empty;
		public string FailureReason { get; set; } = string.Empty;
		public DateTimeOffset CompletedAtUtc { get; set; }
	}

	internal sealed class DeepReviewPairRecord {
		public int AlgorithmVersion { get; set; }
		public Guid GroupId { get; set; }
		public string PathA { get; set; } = string.Empty;
		public string PathB { get; set; } = string.Empty;
		public long FileSizeA { get; set; }
		public long LastWriteTimeUtcTicksA { get; set; }
		public long FileSizeB { get; set; }
		public long LastWriteTimeUtcTicksB { get; set; }
		public string Status { get; set; } = string.Empty;
		public VideoPairReviewResult? Review { get; set; }
		public int AiUpscaleProbability { get; set; }
		public string AiDerivedPath { get; set; } = string.Empty;
		public string AiOriginalPath { get; set; } = string.Empty;
		public string RecommendedKeeperPath { get; set; } = string.Empty;
		public bool VisualExclusionCriteriaMet { get; set; }
		public bool FullTimelineCoverageTrusted { get; set; }
		public bool HasPartialClipEvidence { get; set; }
		public double DurationRatio { get; set; }
		public ContentRelation EffectiveRelation { get; set; }
		public PairDisposition EffectiveDisposition { get; set; }
		public string ExclusionDecisionCode { get; set; } = string.Empty;
		public string ExclusionDecisionReason { get; set; } = string.Empty;
		public bool AppliedAsExclusion { get; set; }
		public string FailureReason { get; set; } = string.Empty;
		public DateTimeOffset CompletedAtUtc { get; set; }
	}
}
