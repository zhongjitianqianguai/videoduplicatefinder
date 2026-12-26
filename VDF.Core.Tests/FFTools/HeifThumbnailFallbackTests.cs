// /*
//     Copyright (C) 2026 0x90d
//     This file is part of VideoDuplicateFinder
//     Video Duplicate Finder is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published by
//     the Free Software Foundation, either version 3 of the License, or
//     (at your option) any later version.
//     Video Duplicate Finder is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY; without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU Affero General Public License for more details.
//     You should have received a copy of the GNU Affero General Public License
//     along with Video Duplicate Finder.  If not, see <http://www.gnu.org/licenses/>.
// */
//

using System;
using System.IO;
using System.Linq;
using VDF.Core.FFTools;

namespace VDF.Core.Tests.FFTools {
	public class HeifThumbnailFallbackTests {
		const string FilterConflict = "Filtergraph 'scale=100:100' was specified for a stream fed from a complex filtergraph. " +
			"Simple and complex filtering cannot be used together for the same stream.";

		[Theory]
		[InlineData(@"C:\media\portrait.JPG", true, FilterConflict, true)]
		[InlineData(@"C:\media\portrait.heic", true, FilterConflict, true)]
		[InlineData(@"C:\media\clip.mp4", true, FilterConflict, false)]
		[InlineData(@"C:\media\portrait.JPG", false, FilterConflict, false)]
		[InlineData(@"C:\media\portrait.JPG", true, "Invalid data found when processing input", false)]
		public void ShouldNormalizeImageThumbnail_OnlyMatchesStillSoftwareFilterConflict(
			string path,
			bool softwareDecodeOnly,
			string diagnostic,
			bool expected) {
			Assert.Equal(expected, FfmpegEngine.ShouldNormalizeImageThumbnail(new FfmpegSettings {
				File = path,
				SoftwareDecodeOnly = softwareDecodeOnly
			}, diagnostic));
		}

		[Theory]
		[InlineData(".HEIC", true)]
		[InlineData(".heif", true)]
		[InlineData(".jpg", true)]
		[InlineData(".mp4", false)]
		public void ScanThumbnailPath_RecognizesStillImages(string extension, bool expected) {
			Assert.Equal(expected, ScanEngine.IsImageExtension(extension));
		}

		[Fact]
		public void BuildImageNormalizationArguments_DecodesOneCompleteImageWithoutSeekingOrFiltering() {
			var arguments = FfmpegEngine.BuildImageNormalizationArguments(@"C:\media\portrait.JPG");

			int inputArgumentIndex = Array.IndexOf(arguments.ToArray(), "-i");
			Assert.True(inputArgumentIndex >= 0);
			Assert.Equal(@"C:\media\portrait.JPG", arguments[inputArgumentIndex + 1]);
			Assert.Contains("-frames:v", arguments);
			Assert.Contains("png", arguments);
			Assert.Contains("image2pipe", arguments);
			Assert.Equal("pipe:1", arguments[^1]);
			Assert.DoesNotContain("-ss", arguments);
			Assert.DoesNotContain("-vf", arguments);
			Assert.DoesNotContain("-map", arguments);
		}

		[Theory]
		[InlineData("portrait.JPG", 0, false)]
		[InlineData("portrait.png", 0, false)]
		[InlineData("portrait.heic", 0, false)]
		[InlineData("clip.mp4", 0, true)]
		[InlineData("animation.gif", 2, true)]
		public void ShouldSeekThumbnailInput_PreservesVideoAndExplicitNonzeroPositions(string file, int seconds, bool expected) {
			Assert.Equal(expected, FfmpegEngine.ShouldSeekThumbnailInput(new FfmpegSettings {
				File = file,
				Position = TimeSpan.FromSeconds(seconds)
			}));
		}

		[Fact]
		public void RetryThumbnailWithNormalizedPng_PreservesMaxWidthAndCustomFilter_ThenDeletesTempFile() {
			var originalSettings = new FfmpegSettings {
				File = @"C:\media\portrait.JPG",
				Position = TimeSpan.FromSeconds(3),
				GrayScale = 0,
				Fullsize = 0,
				MaxWidth = 75,
				JpegQuality = 67,
				SoftwareDecodeOnly = true
			};
			byte[] expectedJpeg = { 1, 2, 3, 4 };
			string? temporaryPath = null;

			byte[]? result = FfmpegEngine.RetryThumbnailWithNormalizedPng(
				originalSettings,
				default,
				(sourcePath, outputPath, _) => {
					Assert.Equal(originalSettings.File, sourcePath);
					Assert.EndsWith(".png", outputPath);
					temporaryPath = outputPath;
					File.WriteAllBytes(outputPath, new byte[] { 5, 6, 7 });
					return true;
				},
				(retrySettings, _) => {
					Assert.Equal(temporaryPath, retrySettings.File);
					Assert.NotEqual(originalSettings.File, retrySettings.File);
					Assert.Equal(originalSettings.Position, retrySettings.Position);
					Assert.Equal(0, retrySettings.GrayScale);
					Assert.Equal(originalSettings.Fullsize, retrySettings.Fullsize);
					Assert.Equal(75, retrySettings.MaxWidth);
					Assert.Equal(67, retrySettings.JpegQuality);
					Assert.True(retrySettings.SoftwareDecodeOnly);
					Assert.True(File.Exists(retrySettings.File));
					Assert.Equal(
						"scale=min(75\\,iw):min(75\\,ih):force_original_aspect_ratio=decrease,hflip",
						FfmpegEngine.BuildThumbnailFilter(retrySettings, "hflip"));
					return expectedJpeg;
				});

			Assert.Same(expectedJpeg, result);
			Assert.NotNull(temporaryPath);
			Assert.False(File.Exists(temporaryPath));
		}

		[Fact]
		public void RetryThumbnailWithNormalizedPng_PreservesGraySamplingAfterNormalization() {
			var settings = new FfmpegSettings {
				File = @"C:\media\portrait.JPG",
				GrayScale = 1,
				MaxWidth = 75,
				SoftwareDecodeOnly = true
			};
			string? temporaryPath = null;
			bool retryCalled = false;
			var gray = new byte[32 * 32];
			var result = FfmpegEngine.RetryThumbnailWithNormalizedPng(
				settings, default,
				(_, outputPath, _) => {
					temporaryPath = outputPath;
					File.WriteAllBytes(outputPath, new byte[] { 1, 2 });
					return true;
				},
				(retrySettings, _) => {
					retryCalled = true;
					Assert.Equal(1, retrySettings.GrayScale);
					Assert.Equal("rotate=90,scale=32:32:flags=bicubic,format=gray",
						FfmpegEngine.BuildThumbnailFilter(retrySettings, "rotate=90"));
					return gray;
				});
			Assert.True(retryCalled);
			Assert.Same(gray, result);
			Assert.NotNull(temporaryPath);
			Assert.False(File.Exists(temporaryPath));
		}

		[Fact]
		public void RetryThumbnailWithNormalizedPng_CleansPartialOutputWithoutRetryOnFailure() {
			var settings = new FfmpegSettings {
				File = @"C:\media\portrait.JPG",
				GrayScale = 1,
				MaxWidth = 75,
				SoftwareDecodeOnly = true
			};
			string? temporaryPath = null;
			bool retryCalled = false;

			byte[]? result = FfmpegEngine.RetryThumbnailWithNormalizedPng(
				settings,
				default,
				(_, outputPath, _) => {
					temporaryPath = outputPath;
					File.WriteAllBytes(outputPath, new byte[] { 1, 2 });
					return false;
				},
				(_, _) => {
					retryCalled = true;
					return new byte[32 * 32];
				});

			Assert.Null(result);
			Assert.False(retryCalled);
			Assert.NotNull(temporaryPath);
			Assert.False(File.Exists(temporaryPath));
		}

		[Fact]
		public void RetryThumbnailWithNormalizedPng_PropagatesCancellationAndDeletesTempFile() {
			var settings = new FfmpegSettings {
				File = @"C:\media\portrait.JPG",
				SoftwareDecodeOnly = true
			};
			using var cancellation = new CancellationTokenSource();
			string? temporaryPath = null;

			Assert.ThrowsAny<OperationCanceledException>(() => FfmpegEngine.RetryThumbnailWithNormalizedPng(
				settings,
				cancellation.Token,
				(_, outputPath, _) => {
					temporaryPath = outputPath;
					File.WriteAllBytes(outputPath, new byte[] { 1 });
					return true;
				},
				(_, token) => {
					cancellation.Cancel();
					token.ThrowIfCancellationRequested();
					return null;
				}));

			Assert.NotNull(temporaryPath);
			Assert.False(File.Exists(temporaryPath));
		}
	}
}
