# AGENTS.md

## Project Overview

Video Duplicate Finder — cross-platform tool for finding duplicate videos/images by visual similarity. .NET 10 solution, AGPLv3 licensed.

## Solution Structure

| Project | Role | Output |
|---------|------|--------|
| `VDF.Core` | Shared library — scan engine, hashing, FFmpeg wrappers, database, settings | Library |
| `VDF.GUI` | Desktop app (Avalonia 12) | WinExe (Native AOT) |
| `VDF.CLI` | Headless CLI (`vdf-cli`) | Exe (Native AOT) |
| `VDF.Web` | ASP.NET Core Blazor web server | Exe (JIT, self-contained) |
| `VDF.Core.Tests` | Unit tests for Core | Test |
| `VDF.CLI.Tests` | Unit tests for CLI | Test |
| `VDF.IntegrationTests` | Integration tests (requires FFmpeg) | Test |
| `VDF.TestSupport` | Shared test utilities (TestVideoGenerator) | Library |
| `VDF.Benchmarks` | BenchmarkDotNet perf benchmarks | Exe |
| `FakeDatabaseGenerator` | Generates test databases | Exe |

`VDF.Core` uses `InternalsVisibleTo` for GUI, CLI, Web, and all test projects.

## Build & Test Commands

```bash
# Build
dotnet build VideoDuplicateFinder.sln

# Build individual projects (release)
dotnet publish VDF.GUI/VDF.GUI.csproj -c Release --self-contained -r win-x64
dotnet publish VDF.CLI/VDF.CLI.csproj -c Release --self-contained -r win-x64
dotnet publish VDF.Web/VDF.Web.csproj -c Release --self-contained -r win-x64

# Run tests (unit tests — no FFmpeg needed)
dotnet test VDF.Core.Tests/VDF.Core.Tests.csproj -c Release -v q
dotnet test VDF.CLI.Tests/VDF.CLI.Tests.csproj -c Release -v q

# Run integration tests (requires FFmpeg on PATH)
dotnet test VDF.IntegrationTests/VDF.IntegrationTests.csproj -c Release -v normal
```

CI runs unit tests first, then installs FFmpeg via `choco install ffmpeg` before integration tests. Locally, install FFmpeg and ensure `ffmpeg`/`ffprobe` are on PATH.

## Test Framework

- **xUnit** across all test projects
- `VDF.IntegrationTests` uses `Xunit.SkippableFact` — tests skip gracefully when FFmpeg is unavailable locally (but fail on CI)
- `FfmpegFixture` generates synthetic test videos at runtime via FFmpeg CLI; shared via `[CollectionDefinition("Ffmpeg")]`
- `VDF.TestSupport.TestVideoGenerator` is the shared helper for creating test videos

## Code Style (from .editorconfig)

- **Tabs** for indentation (tab_width=4), except `.yml`, `.csproj`, `.xaml` use spaces
- **Egyptian braces** (`csharp_new_line_before_open_brace = none`)
- **No `this.` prefix** (`dotnet_style_qualification_for_* = false`)
- **No accessibility modifiers** when not required (`dotnet_style_require_accessibility_modifiers = never`)
- **Prefer `var`** when type is apparent
- **Braces optional** (`csharp_prefer_braces = false`) — single-line `if`/`else` without braces is fine
- **Nullable reference types** enabled (`<Nullable>enable</Nullable>`)
- **`AllowUnsafeBlocks`** enabled in Core, GUI, CLI, and Web

## License Header

Every `.cs` file must have the AGPL license header. The `.editorconfig` `file_header_template` defines it. Format:

```csharp
// /*
//     Copyright (C) 2026 0x90d
//     This file is part of VideoDuplicateFinder
//     ...full AGPL v3 text...
// */
//
```

## Architecture Notes

- **ScanEngine** (`VDF.Core/ScanEngine.cs`, ~2100 lines) is the central orchestrator — scan, hash, compare, partial clip detection
- **FFmpeg** is required at runtime (not compile-time). Two modes: CLI invocation (`FfmpegEngine`) and native binding (`FFmpegNative`). Native binding requires FFmpeg 8.x shared libraries
- **Database**: `ScannedFiles.db` using MemoryPack serialization
- **Localization**: JSON files in `VDF.Core/Assets/Locales/` and `VDF.GUI/Assets/Locales/` (en, de, es, fr, pt, zh-Hans). Embedded resources in Core; Avalonia resources in GUI
- **Partial clip detection**: Chromaprint-style audio fingerprinting in `VDF.Core/Chromaprint/`
- **pHash**: Perceptual hashing in `VDF.Core/pHash/`

## CI/CD

- **PR checks** (`.github/workflows/dotnetcore.yml`): build all 3 apps + unit tests on `windows-latest`, integration tests after FFmpeg install
- **Release builds** (`.github/workflows/releases.yml`): Native AOT for GUI/CLI, self-contained JIT for Web. Builds for win-x64, linux-x64, linux-arm64, osx-x64, osx-arm64. Published to `4.0.x` tag on every push
- **Docker** (`.github/workflows/docker.yml`): multi-arch (amd64/arm64) image for VDF.Web, published to GHCR

## Contributing Conventions

- One PR per fix/addition — don't merge unrelated changes
- Describe what the PR does (unless it references an existing issue)
- For larger changes, open an issue first for discussion
