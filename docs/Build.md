# Build Media Compliance Reviewer

Run these commands from the Git repository root or from the project folder containing `build.ps1` in the extracted developer ZIP. Open `MediaComplianceReviewer.csproj` to edit the WPF application. The portable executable embeds the managed assembly in a native x64 host.

## Managed build and checks

Use Windows PowerShell and the Windows .NET Framework 4.7.2 or later. The build script uses the x64 Framework compiler with C# 5 and emits the matching PDB in `.build/`.

```powershell
.\build.ps1 -ManagedOnly
.\tests\Run.ps1 -ManagedOnly
```

## Portable Windows build

Use Ubuntu 24.04 under WSL with Bash, OpenSSL, Python 3, curl, tar, make, CMake, Ninja and `glslc`. The scripts fetch and verify pinned sources and LLVM-MinGW. Set `MCR_MINGW_BIN` in WSL to use an existing toolchain or `MCR_GLSLC` to point to a shader compiler outside `PATH`.

```powershell
wsl.exe -d Ubuntu-24.04 -- bash native/build-codecs.sh
wsl.exe -d Ubuntu-24.04 -- bash native/build-av1.sh
wsl.exe -d Ubuntu-24.04 -- bash native/build-ai.sh
wsl.exe -d Ubuntu-24.04 -- bash native/build-gemma.sh
.\build.ps1
.\tests\Run.ps1 -Executable '.\dist\Media Compliance Reviewer.exe'
```

For a build with hidden data scanning, follow the [companion preparation instructions](../steganography/README.md#build) before running `build.ps1`. For the optional AI and media test inputs, see the [Windows regression guide](../tests/README.md). See [Packaging](Packaging.md) to create paired Windows and developer ZIPs from a clean Git checkout.

## Source layout

| Path | Responsibility |
| --- | --- |
| `App/` | WPF interface, command-line entry points and application checks |
| `Core/` | Media scanning, review database, evidence handling and analysis coordination |
| `native/` | Windows executable host, native decoders, inference libraries and build scripts |
| `steganography/` | Optional hidden data companion and its build and test inputs |
| `tests/` | Managed and full Windows regression runners |
| `browser/` | Deprecated HTML edition and legacy backup reader |

Keep compatibility and lifecycle comments next to the code they describe. Explain constraints such as worker ownership, schema compatibility or cancellation ordering. Keep user instructions in the guides and remove a comment when the constraint it describes changes.

### Windows code map

- `App/MainWindowControls.cs` binds the runtime XAML names and types. `App/ReviewerWindowBindings.cs` connects controls to commands. The other `ReviewerWindow*` files handle database selection, paging, review and shutdown.
- `Core/Database.cs` defines database creation and review writes. `Core/ReviewerEngine.cs` owns the read, write and result queues. `Core/ReviewPage.cs` keeps gallery filtering, sorting, projection and row mapping together.
- `Core/Scan.cs` coordinates scans. `ScanManifest.cs`, `ScanDiscovery.cs` and `ScanWorkers.cs` handle source roots, file discovery and queued work respectively. `ScanCommands.cs` exposes start, resume and cancellation.
- `Core/Evidence.cs` manages the Supervisor session. Capture, cleanup, read and export each live in a corresponding `Evidence*` file. Keep the authorization and publication checks with the command that owns them.

Use the repository's C# layout settings and keep changes compatible with C# 5. Use individual statements for state changes, give SQL result fields meaningful aliases, and keep locks, cleanup and ownership transfers visible.

## Build the Marqo model file

To reproduce the model export, use `native/export-marqo.py` with Marqo's original `model.safetensors` and the output filename. The export uses PyTorch 2.6.0 CPU, torchvision 0.21.0, timm 1.0.15, ONNX 1.17.0 and ONNX Runtime 1.21.1. The exporter checks the original checkpoint and verifies the conversion on generated inputs. [Marqo's original checkpoint](https://huggingface.co/Marqo/nsfw-image-detection-384/blob/main/model.safetensors)

## Third-party source and licenses

- SQLite 3.54.1 uses the public-domain upstream amalgamation. SQLite3 Multiple Ciphers 2.6.1 integrates authenticated page encryption and carries its own notices. [SQLite source](https://www.sqlite.org/2026/sqlite-amalgamation-3540100.zip), [SQLite3 Multiple Ciphers source](https://github.com/utelle/SQLite3MultipleCiphers/tree/v2.6.1), [bundled notices](../native/COPYING.sqlite3mc)
- FFmpeg 9.0.2 is built as a static LGPL 2.1-or-later decoder subset. About includes the license. For relinking, use the source, native build recipes and C#/WPF source in this project. The build recipe accepts an explicitly selected local FFmpeg source tree through `MCR_FFMPEG_SOURCE` so that you can rebuild with your changes. [FFmpeg corresponding source](https://ffmpeg.org/releases/ffmpeg-9.0.2.tar.xz)
- dav1d 1.5.4 supplies the software AV1 decoder under the BSD 2-Clause license. [dav1d source](https://downloads.videolan.org/pub/videolan/dav1d/1.5.4/)
- OpenCV 5.0.0 supplies the linked CPU inference engine under Apache 2.0. About includes the corresponding third-party notices. The Marqo weights use Apache 2.0 and are converted to ONNX. [OpenCV source](https://github.com/opencv/opencv/tree/5.0.0), [Marqo model card](https://huggingface.co/Marqo/nsfw-image-detection-384)
- llama.cpp b12141 supplies the linked Gemma CPU and Vulkan inference engines under MIT. The optional Google Gemma 4 E2B weights use Apache 2.0. [llama.cpp source](https://github.com/ggml-org/llama.cpp/tree/b12141), [Google Gemma model card](https://ai.google.dev/gemma/docs/core/model_card_4)
