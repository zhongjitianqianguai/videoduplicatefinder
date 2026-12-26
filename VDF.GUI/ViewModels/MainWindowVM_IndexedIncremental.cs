// /*
//     Copyright (C) 2026 0x90d
//     This file is part of VideoDuplicateFinder
//     VideoDuplicateFinder is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published by
//     the Free Software Foundation, either version 3 of the License, or (at your
//     option) any later version.
//     VideoDuplicateFinder is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY; without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU Affero General Public License for more details.
//     You should have received a copy of the GNU Affero General Public License
//     along with VideoDuplicateFinder.  If not, see <http://www.gnu.org/licenses/>.
// */
//

using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Avalonia.Threading;
using VDF.Core.Utils;
using VDF.Core.ViewModels;
using VDF.GUI.Data;
using VDF.GUI.Utils;

namespace VDF.GUI.ViewModels {
	public partial class MainWindowVM {
		async Task<(int Added, bool Published)> MergeIndexedIncrementalAsync(IndexedResultsSession session,
			IReadOnlyList<DuplicateItem> refinedCandidates, HashSet<string> affectedPaths,
			DeepReviewDisplayIndex reviewIndex, CancellationToken token) {
			var exclusions = Scanner.LiveBlacklist;
			var directories = SettingsFile.Instance.Blacklists.ToArray();
			if (!session.Source.Blacklists.All(directories.Contains))
				throw new IOException("排除目录已移除，请重新打开结果包后继续。");
			using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, session.Lifetime.Token);
			token = lifetime.Token;
			await scanResultsExportGate.WaitAsync(token);
			try {
				session.PendingQuery?.Cancel();
				session.PathScan?.Cancel();
				await CancelAutomaticAiUpscaleDetection();
				await session.Remote.WaitAsync(token);
				try {
					await session.Worker.WaitAsync(token);
					try {
						return await StageAndCommitAsync();
					}
					finally { session.Worker.Release(); }
				}
				finally { session.Remote.Release(); }
			}
			finally { scanResultsExportGate.Release(); }

			async Task<(int Added, bool Published)> StageAndCommitAsync() {
				var revision = session.Revision;
				var edits = new Dictionary<long, DiskResultRowEdit>(session.EditedRows);
				var checks = new Dictionary<long, bool>(session.CheckedEdits);
				var blacklist = new HashSet<PathPair>(PairBlacklist);
				var groupBlacklist = GroupBlacklist.Select(group => new HashSet<string>(group, group.Comparer)).ToList();
				string thumbnailSuffix = "|incremental=" + Guid.NewGuid().ToString("N");
				var provider = ThumbCacheHelpers.Provider;
				bool previews = SettingsFile.Instance.GeneratePreviewThumbnails;
				int width = SettingsFile.Instance.ThumbnailMaxWidth;
				var analyzed = new HashSet<PathPair>();
				void EnsureSnapshot() {
					token.ThrowIfCancellationRequested();
					if (exclusions != Scanner.LiveBlacklist) throw new ExclusionsChangedException();
					if (!ReferenceEquals(indexedResults, session) || session.Revision != revision ||
						!ReferenceEquals(provider, ThumbCacheHelpers.Provider) ||
						!MatchesSnapshot(edits, session.EditedRows) || !MatchesSnapshot(checks, session.CheckedEdits) ||
						!blacklist.SetEquals(PairBlacklist) ||
						!directories.SequenceEqual(SettingsFile.Instance.Blacklists) ||
						session.Source.ExcludeFrames != SettingsFile.Instance.ExcludeGeneratedFrames)
						throw new IOException("合并期间结果、筛选规则或复核状态发生变化，增量任务已保留。");
				}

				string PolicyKey() {
					string groups = FingerprintPolicyFile(session.Source.GroupsFile);
					if (groups != session.AppliedGroupFingerprint || !blacklist.IsSupersetOf(session.AppliedPairs))
						throw new IOException("原结果的黑名单规则有变化，请重新打开结果包后继续。");
					byte[]? bytes = File.Exists(session.Source.PairsFile) ? File.ReadAllBytes(session.Source.PairsFile) : null;
					using var stream = bytes is { Length: > 0 } ? new MemoryStream(bytes, writable: false) : null;
					if (stream == null ? blacklist.Count != 0 : !blacklist.SetEquals(PairBlacklistStore.ReadStrict(stream)))
						throw new IOException("黑名单文件与当前复核状态不一致。");
					string pairs = bytes == null ? "\0" : "\0" + Convert.ToHexString(SHA256.HashData(bytes));
					string policy = string.Join('\0', directories) + "\0" + session.Source.ExcludeFrames + groups + pairs;
					return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(policy)));
				}

				EnsureSnapshot();
				ScanProgressText = "正在后台合并增量结果...";
				return await Task.Run(() => {
					using var files = IncrementalStageFiles.Create(session.PackagePath, token);
					string staged = files.PackagePath, stagedIndex = files.IndexPath;
					var index = session.Index;
					var changed = affectedPaths;
					if (!directories.SequenceEqual(session.Source.Blacklists)) {
						changed = new(affectedPaths, PathComparer.ForCurrentPlatform);
						var filter = new VDF.Core.ScanEngine.LiveExclusions(directories);
						using var query = index.Connection.CreateCommand();
						query.CommandText = "SELECT path FROM rows";
						using var reader = query.ExecuteReader();
						while (reader.Read()) {
							token.ThrowIfCancellationRequested();
							string path = reader.GetString(0);
							if (filter.MatchesFile(path)) changed.Add(path);
						}
					}
					var plan = index.PlanIncrementalMerge(refinedCandidates, changed, token);
					var regroup = index.FindIncrementalReviewGroups([], blacklist.Except(session.AppliedPairs), token);
					regroup.UnionWith(plan.ChangedGroups);
					var replace = index.FindIncrementalReviewGroups([], reviewIndex.ReviewedPairs, token);
					replace.UnionWith(regroup);
					using (var lookup = index.Connection.CreateCommand()) {
						lookup.CommandText = "SELECT group_id FROM rows WHERE id=$id";
						var id = lookup.Parameters.Add("$id", Microsoft.Data.Sqlite.SqliteType.Integer);
						foreach (long edited in edits.Keys.Concat(checks.Keys).Distinct()) {
							token.ThrowIfCancellationRequested();
							id.Value = edited;
							if (lookup.ExecuteScalar() is byte[] group) replace.Add(new Guid(group));
						}
					}
					int added = 0;
					var reused = new Dictionary<string, (string Key, int Width, List<TimeSpan> Times, string? Suffix)>(PathComparer.ForCurrentPlatform);
					List<DuplicateItemVM> Prepare(Guid groupId) {
						var baseline = index.ReadIncrementalGroup(plan, groupId, token)
							.Select(entry => entry.Item).ToList();
						foreach (var row in baseline) ApplyIndexedEdits(row, edits, checks);
						var rows = baseline.Count == 0 ? baseline : PrepareImportedResultItems(baseline, DeepReviewDisplayIndex.Empty,
							directories, groupBlacklist, blacklist, session.Source.ExcludeFrames, log: false).Items;
						var fresh = rows.Where(row => row.IndexedResultId == 0).ToList();
						if (fresh.Count != 0) {
							foreach (var row in fresh) {
								row.IncrementalThumbnailSuffix = thumbnailSuffix;
								if (reused.TryGetValue(row.ItemInfo.Path, out var earlier)) {
									row.ThumbnailKey = earlier.Key;
									row.IncrementalThumbnailSuffix = earlier.Suffix;
									row.ItemInfo.ThumbnailWidth = earlier.Width;
									row.ItemInfo.ThumbnailTimestamps = earlier.Times;
								}
								else if (!affectedPaths.Contains(row.ItemInfo.Path) && IsThumbnailMissing(row)) {
									var prior = index.ReadPriorPreview(row.ItemInfo.Path);
									if (prior != null) {
										ApplyIndexedEdits(prior, edits, checks);
										if (prior.ItemInfo.ThumbnailWidth >= width && !IsThumbnailMissing(prior))
											CopyIncrementalThumbnail(prior, row);
									}
								}
							}
							Dispatcher.UIThread.InvokeAsync(async () => {
								if (previews)
									await PrepareIncrementalThumbnailsAsync(baseline, fresh, affectedPaths, token);
								foreach (var group in IndexAffectedVideoGroups(rows, fresh, affectedPaths))
									await DetectAiUpscaleInGroupSilently(group, token, analyzed);
							}).GetAwaiter().GetResult();
							foreach (var row in fresh)
								if (!IsThumbnailMissing(row))
									reused.TryAdd(row.ItemInfo.Path, (row.ThumbnailKey, row.ItemInfo.ThumbnailWidth, row.ItemInfo.ThumbnailTimestamps, row.IncrementalThumbnailSuffix));
							added = checked(added + fresh.Count);
						}
						ApplyJobReviewSummaries(rows, reviewIndex);
						return rows;
					}
					string policyKey = PolicyKey();
					if (replace.Count == 0 && plan.NewGroupIds.Count == 0 && !index.HasPrunedRows &&
						policyKey == session.Source.PolicyKey) {
						using var lease = DiskResultIndex.AcquireBuildLease(session.PackagePath + ".browse.sqlite", token);
						if (ResultPackageRevision.Read(session.PackagePath) != revision)
							throw new IOException("增量合并期间结果包已变化。");
						Dispatcher.UIThread.Invoke(EnsureSnapshot);
						return (0, false);
					}
					index.StageDelta(session.PackagePath, staged, stagedIndex, policyKey, replace,
						Prepare, plan.NewGroupIds.SelectMany(Prepare),
						provider == null ? null : archive => provider.WriteIncrementalEntries(archive, token), token);
					token.ThrowIfCancellationRequested();
					if (PolicyKey() != policyKey) throw new IOException("合并期间黑名单文件发生变化。");
					files.RecordCommitIntent(revision, ResultPackageRevision.Read(staged));
					DiskResultIndex.PublishIncrementalPackage(revision, staged, stagedIndex, session.PackagePath,
						policyKey, publish => Dispatcher.UIThread.Invoke(() => { EnsureSnapshot(); publish(); }), token);
					return (added, true);
				}, token);
			}
		}

		static bool MatchesSnapshot<T>(Dictionary<long, T> snapshot, Dictionary<long, T> live) =>
			snapshot.Count == live.Count && snapshot.All(pair => live.TryGetValue(pair.Key, out var current) &&
				EqualityComparer<T>.Default.Equals(pair.Value, current));
	}
}
