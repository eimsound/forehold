# Desktop and Web releases

The [Release workflow](../../.github/workflows/release.yml) builds version `0.1.0-preview.2` by default. Use **Run workflow** with **publish** unchecked for a dry run, including both Docker platforms. Verification, the four desktop builds and the Web build run in parallel after version validation. With publication enabled, the final job waits for all six to succeed, checks all 18 files (nine downloads and their checksums), pushes the image and creates or updates the GitHub release. A push of a version tag such as `v0.1.0-preview.2` enables publication automatically. Versions with a prerelease suffix use the `preview` image channel. Stable versions use `latest`.

## Desktop

Use a clean checkout, Python 3.10+ and .NET SDK 11.0.100. Build each Native AOT package on its target OS and architecture.

| RID | Host requirements | Output |
| --- | --- | --- |
| `linux-x64`, `linux-arm64` | Ubuntu 24.04 in CI with `clang zlib1g-dev squashfs-tools desktop-file-utils` | `.AppImage` and `.tar.gz` with `forehold` and `forehold.desktop` |
| `osx-arm64` | Apple silicon with Xcode and command line tools | `.tar.gz` with `Forehold.app/Contents/MacOS/Forehold` |
| `win-x64` | Visual Studio C++ desktop tools, Windows SDK and Windows PowerShell | `.zip` with `Forehold.exe` |

```sh
python3 tools/release/package_desktop.py --rid linux-x64 0.1.0-preview.2
# Equivalent on Linux x64
tools/release/linux-x64.sh 0.1.0-preview.2
```

The Linux packaging step downloads [AppImage/type2-runtime 20251108](https://github.com/AppImage/type2-runtime/releases/tag/20251108). To reuse a local copy, set `FOREHOLD_APPIMAGE_RUNTIME` to the path of `runtime-x86_64` or `runtime-aarch64`. Both paths require the exact SHA-256 pinned in [appimage.py](appimage.py). The script checks the desktop entry when `desktop-file-validate` is available. Its two main categories can produce an informational menu hint.

The script packs a root-owned SquashFS with fixed timestamps. It extracts the image at the runtime length with `unsquashfs` and also runs `--appimage-extract` on a matching Linux host. Neither check needs FUSE. For launch and shortcut setup see [Desktop](../../docs/desktop.md#connect).

The Linux build host affects the minimum glibc version. Inspect the extracted executable with `readelf --version-info` and check startup with a clean profile in a graphical session. Windows embeds a manifest and converts the PNG to an ICO on the Windows host. The executable has no Authenticode signature.

Fuju preview.38 and Fuju.Terminal preview.38 include objects targeting macOS 27. The packaging script probes clang's arm64 macOS 27 target and queries the installed SDK version for the link target if Xcode rejects it. If that query fails, the link target defaults to 26.0. The app still requires macOS 27. Fuju creates the bundle and ICNS. The script adds the in-app PNG to Resources, signs the updated bundle ad hoc and verifies the signature. This preview has no Developer ID signature or notarization.

## Web

Install `wasm-tools` even with managed AOT disabled. Fuju links native WebAssembly libraries with Emscripten. The script publishes one client and three servers. The portable `web` bundle requires ASP.NET Core 11. The `web-linux-x64` and `web-linux-arm64` bundles include their runtimes.

```sh
dotnet workload install wasm-tools
python3 tools/release/package_web.py 0.1.0-preview.2
docker build -f deploy/web/Dockerfile -t forehold-web:local artifacts/web-docker
```

The workflow uses that portable context for `ghcr.io/eimsound/forehold-web:0.1.0-preview.2` on `linux/amd64` and `linux/arm64`. See [Web deployment](../../docs/web.md#release-bundles) for local hosting and installation from an archive.

## Verification and notices

The Python scripts stage clean outputs, normalize archive metadata, verify each archived file and mode, and write matching SHA-256 files under `artifacts/release/`. They do not upload or tag anything. In that directory run `sha256sum -c -- *.sha256` on Linux or `shasum -a 256 -c *.sha256` on macOS. On Windows compare `Get-FileHash` output with the supplied digest.

Run `python3 -B -m unittest discover -s tools/release` from the repository root with the SDK and workload installed. It checks archive reproducibility and restores each graph in turn. To regenerate notices separately run `python3 tools/release/notices.py output.txt --target desktop --rid linux-x64` immediately after the matching publish. For Web use `--target web` and omit the RID for the portable server.

Only the AppImage appends [the runtime notices](licenses/type2-runtime). When changing the pin, check the tagged [license](https://github.com/AppImage/type2-runtime/blob/20251108/LICENSE), [link inputs](https://github.com/AppImage/type2-runtime/blob/20251108/src/runtime/Makefile) and [dependency builds](https://github.com/AppImage/type2-runtime/blob/20251108/scripts/common/install-dependencies.sh). These include [patched libfuse 3.15.0](https://github.com/AppImage/type2-runtime/blob/20251108/patches/libfuse/mount.c.diff) and [squashfuse 0.5.2](https://github.com/vasi/squashfuse/blob/0.5.2/LICENSE). The [Alpine 3.21 package revisions at release](https://github.com/alpinelinux/aports/tree/3eefe013233a0474c75a51fdc0ba509d01efeb79) supply musl 1.2.5, zstd 1.5.6, zlib 1.3.1 and mimalloc 2.1.7.

The notice generator uses restored packages, the Native AOT runtime and compiler or Web runtime notices, containerd and CRI definitions, and connection icon credits. The following packages refer to license expressions in their NuGet manifests. The copies in `licenses/` come from the repository revisions recorded in those manifests. Review the matching text and update the version map when upgrading.

- [Google.Protobuf 3.37.1](https://github.com/protocolbuffers/protobuf/blob/cd9ea386b0feb3983d4e9ea59bd5c07bd36f8183/LICENSE)
- [Grpc.Core.Api, Grpc.Net.Client and Grpc.Net.Common 2.85.0](https://github.com/grpc/grpc-dotnet/blob/a7767e28a2c2f4e89a17e9efb95f75e8a82637d0/LICENSE)
- [YamlDotNet 18.1.2](https://github.com/aaubry/YamlDotNet/blob/96e95091cd4f554fe0e6b5adfdd78032aed87272/LICENSE.txt)
