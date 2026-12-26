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

using VDF.CLI.Commands;
using VDF.CLI.Output;
using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.CLI.Tests.Commands;

public class DeepReviewUnavailableEvidenceTests {
	[Fact]
	public void CanReuseUnavailable_MigratesUnchangedLegacyDecodeFailure() {
		long lastWrite = DateTime.UtcNow.AddHours(-2).Ticks;
		var identity = VideoReviewFileIdentity.Create(@"E:\legacy.mp4", 1234, lastWrite,
			PersistentDeepReviewRunner.AlgorithmVersion);
		var record = new DeepReviewFileRecord {
			AlgorithmVersion = PersistentDeepReviewRunner.AlgorithmVersion,
			Path = identity.NormalizedPath,
			Status = PersistentDeepReviewRunner.ErrorStatus,
			FailureReason = PersistentDeepReviewRunner.DecodeFailureReason,
			CompletedAtUtc = DateTimeOffset.UtcNow.AddHours(-1)
		};

		Assert.True(PersistentDeepReviewRunner.CanReuseUnavailable(record, identity));
	}

	[Fact]
	public void CanReuseUnavailable_RejectsSourceChangedAfterLegacyFailure() {
		long lastWrite = DateTime.UtcNow.Ticks;
		var identity = VideoReviewFileIdentity.Create(@"E:\changed.mp4", 1234, lastWrite,
			PersistentDeepReviewRunner.AlgorithmVersion);
		var record = new DeepReviewFileRecord {
			AlgorithmVersion = PersistentDeepReviewRunner.AlgorithmVersion,
			Status = PersistentDeepReviewRunner.ErrorStatus,
			FailureReason = PersistentDeepReviewRunner.DecodeFailureReason,
			CompletedAtUtc = DateTimeOffset.UtcNow.AddHours(-1)
		};

		Assert.False(PersistentDeepReviewRunner.CanReuseUnavailable(record, identity));
	}

	[Fact]
	public void ReviewPair_UnavailableEvidence_RemainsManualAndNeverExcluded() {
		var groupId = Guid.NewGuid();
		var first = Video(groupId, @"E:\missing.mp4");
		var second = Video(groupId, @"E:\present.mp4");
		var candidate = new DeepReviewPairCandidate(groupId, new PathPair(first.Path, second.Path), first, second);
		var secondIdentity = VideoReviewFileIdentity.Create(second.Path, 4321, DateTime.UtcNow.Ticks,
			PersistentDeepReviewRunner.AlgorithmVersion);
		var identities = new Dictionary<string, VideoReviewFileIdentity>(StringComparer.OrdinalIgnoreCase) {
			[second.Path] = secondIdentity
		};
		var unavailable = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
			[first.Path] = "Video file not found."
		};
		string cacheDirectory = Path.Combine(Path.GetTempPath(), $"vdf-unavailable-{Guid.NewGuid():N}");
		try {
			var record = PersistentDeepReviewRunner.ReviewPair(candidate,
				new VideoReviewFeatureCache(cacheDirectory), identities, unavailable,
				new Dictionary<string, string>(), aiResult: null);

			Assert.Equal(PersistentDeepReviewRunner.UnavailableStatus, record.Status);
			Assert.Equal(ContentRelation.Unknown, record.EffectiveRelation);
			Assert.Equal(PairDisposition.ManualReview, record.EffectiveDisposition);
			Assert.Equal("evidence-unavailable", record.ExclusionDecisionCode);
			Assert.False(record.AppliedAsExclusion);
			Assert.Equal(0, record.FileSizeA);
			Assert.Equal(secondIdentity.FileSize, record.FileSizeB);
			Assert.Contains("manual review", record.ExclusionDecisionReason, StringComparison.OrdinalIgnoreCase);
		}
		finally {
			if (Directory.Exists(cacheDirectory)) Directory.Delete(cacheDirectory, recursive: true);
		}
	}

	[Fact]
	public void IsCurrent_PriorAppliedPair_IsRejectedWhenEndpointBecomesUnavailable() {
		string firstPath = @"E:\first.mp4";
		string secondPath = @"E:\second.mp4";
		var firstIdentity = VideoReviewFileIdentity.Create(firstPath, 100, DateTime.UtcNow.AddMinutes(-2).Ticks,
			PersistentDeepReviewRunner.AlgorithmVersion);
		var secondIdentity = VideoReviewFileIdentity.Create(secondPath, 200, DateTime.UtcNow.AddMinutes(-1).Ticks,
			PersistentDeepReviewRunner.AlgorithmVersion);
		var identities = new Dictionary<string, VideoReviewFileIdentity>(StringComparer.OrdinalIgnoreCase) {
			[firstPath] = firstIdentity,
			[secondPath] = secondIdentity
		};
		var record = new DeepReviewPairRecord {
			AlgorithmVersion = PersistentDeepReviewRunner.AlgorithmVersion,
			PathA = firstPath,
			PathB = secondPath,
			FileSizeA = firstIdentity.FileSize,
			LastWriteTimeUtcTicksA = firstIdentity.LastWriteTimeUtcTicks,
			FileSizeB = secondIdentity.FileSize,
			LastWriteTimeUtcTicksB = secondIdentity.LastWriteTimeUtcTicks,
			Status = PersistentDeepReviewRunner.CompletedStatus,
			AppliedAsExclusion = true
		};
		var noFailures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

		Assert.True(PersistentDeepReviewRunner.IsCurrent(record, identities, noFailures, noFailures));
		Assert.False(PersistentDeepReviewRunner.IsCurrent(record, identities,
			new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
				[firstPath] = PersistentDeepReviewRunner.DecodeFailureReason
			}, noFailures));
	}

	[Fact]
	public void ReviewPair_FailedEndpointWithIdentity_OverridesUnavailableAndCannotExclude() {
		var groupId = Guid.NewGuid();
		var first = Video(groupId, @"E:\failed.mp4");
		var second = Video(groupId, @"E:\present.mp4");
		var candidate = new DeepReviewPairCandidate(groupId, new PathPair(first.Path, second.Path), first, second);
		var firstIdentity = VideoReviewFileIdentity.Create(first.Path, 111, DateTime.UtcNow.AddMinutes(-2).Ticks,
			PersistentDeepReviewRunner.AlgorithmVersion);
		var secondIdentity = VideoReviewFileIdentity.Create(second.Path, 222, DateTime.UtcNow.AddMinutes(-1).Ticks,
			PersistentDeepReviewRunner.AlgorithmVersion);
		var identities = new Dictionary<string, VideoReviewFileIdentity>(StringComparer.OrdinalIgnoreCase) {
			[first.Path] = firstIdentity,
			[second.Path] = secondIdentity
		};
		var unavailable = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
			[first.Path] = PersistentDeepReviewRunner.DecodeFailureReason
		};
		var failures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
			[first.Path] = "Contact-sheet JPEG encoding failed."
		};
		string cacheDirectory = Path.Combine(Path.GetTempPath(), $"vdf-failed-{Guid.NewGuid():N}");
		try {
			var record = PersistentDeepReviewRunner.ReviewPair(candidate,
				new VideoReviewFeatureCache(cacheDirectory), identities, unavailable, failures, aiResult: null);

			Assert.Equal(PersistentDeepReviewRunner.ErrorStatus, record.Status);
			Assert.Equal(ContentRelation.Unknown, record.EffectiveRelation);
			Assert.Equal(PairDisposition.ManualReview, record.EffectiveDisposition);
			Assert.Equal("evidence-error", record.ExclusionDecisionCode);
			Assert.Equal(failures[first.Path], record.FailureReason);
			Assert.Equal(firstIdentity.FileSize, record.FileSizeA);
			Assert.False(record.AppliedAsExclusion);
		}
		finally {
			if (Directory.Exists(cacheDirectory)) Directory.Delete(cacheDirectory, recursive: true);
		}
	}

	[Fact]
	public void ClassifyFileFailure_OnlyConfirmedDecodeInsufficiencyIsUnavailable() {
		Assert.Equal(PersistentDeepReviewRunner.MissingStatus,
			PersistentDeepReviewRunner.ClassifyFileFailure(new FileNotFoundException("missing")));
		Assert.Equal(PersistentDeepReviewRunner.UnavailableStatus,
			PersistentDeepReviewRunner.ClassifyFileFailure(
				new DeepReviewDecodeUnavailableException(PersistentDeepReviewRunner.DecodeFailureReason)));
		Assert.Equal(PersistentDeepReviewRunner.ErrorStatus,
			PersistentDeepReviewRunner.ClassifyFileFailure(
				new InvalidDataException("Contact-sheet JPEG encoding failed.")));
		Assert.Equal(PersistentDeepReviewRunner.ErrorStatus,
			PersistentDeepReviewRunner.ClassifyFileFailure(new IOException("cache write failed")));
	}

	[Fact]
	public void IsTerminalReview_AcceptsUnavailableButRejectsFailures() {
		Assert.True(PersistentDeepReviewRunner.IsTerminalReview(
			totalFiles: 57_586, completedFiles: 57_471, unavailableFiles: 115, failedFiles: 0,
			totalPairs: 50_869, completedPairs: 50_743, unavailablePairs: 126, failedPairs: 0));
		Assert.False(PersistentDeepReviewRunner.IsTerminalReview(
			totalFiles: 57_586, completedFiles: 57_471, unavailableFiles: 114, failedFiles: 1,
			totalPairs: 50_869, completedPairs: 50_743, unavailablePairs: 126, failedPairs: 0));
	}

	static DuplicateItem Video(Guid groupId, string path) => new() {
		GroupId = groupId,
		Path = path,
		Duration = TimeSpan.FromMinutes(10),
		IsImage = false
	};
}
