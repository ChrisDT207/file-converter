# File converter - Standalone Desktop File Converter & Studio

A modern, high-performance desktop application for batch file conversion, document merging, page splitting, and format transformation (inspired by iLovePDF). Built with a **React (TypeScript)** frontend and a robust **.NET 8 C#** backend, packaged into a standalone Windows desktop `.exe` via WPF and Edge WebView2.

---

## 1. 3-Layer N-Tier Architecture

The project strictly adheres to Object-Oriented Programming (OOP) and N-Tier separation of concerns:

```
file-converter/
├── FileConverter.sln                    # Root Solution File
├── build.bat                            # 1-Click Build & Packaging Script
├── run-dev.bat                          # Hot-Reload Development Runner
│
├── FileConverter.Desktop/               # [LAYER 1: PRESENTATION - DESKTOP HOST]
│   ├── App.xaml / App.xaml.cs           # DI Container Registration (Microsoft.Extensions.DependencyInjection)
│   ├── MainWindow.xaml / .cs            # WebView2 Host Window, OS Drag-and-Drop, Virtual Host Mapping
│   ├── Bridge/
│   │   └── IpcBridge.cs                 # Type-Safe Bidirectional JSON-RPC IPC Dispatcher
│   ├── Services/
│   │   └── NativeDialogService.cs       # Native Windows OpenFileDialog & OpenFolderDialog Implementation
│   └── FileConverter.Desktop.csproj     # Packages React dist into output wwwroot
│
├── client/                              # [LAYER 1: PRESENTATION - REACT UI]
│   ├── index.html                       # Desktop Web Application Host
│   ├── src/
│   │   ├── components/
│   │   │   ├── Header.tsx               # App Branding, Destination Directory, Dark Mode Toggle
│   │   │   ├── DropZone.tsx             # Prominent Drag & Drop Zone, "Browse Files" Trigger
│   │   │   ├── FileQueue.tsx            # Unlimited Queue, Format Chips, Bulk Selection, Removal
│   │   │   ├── ActionBar.tsx            # Context-Aware Actions (PDF, Word, Text, Merge, Split)
│   │   │   ├── SplitModal.tsx           # Page Range Selector (Single Pages or Custom Expressions)
│   │   │   └── ConversionModal.tsx      # Real-Time Progress Bar, Completion Stats & Output Links
│   │   ├── services/
│   │   │   └── nativeBridge.ts          # Type-Safe WebView2 Bridge with Browser Fallback Simulation
│   │   ├── types/
│   │   │   └── index.ts                 # DTOs, Enums, and Protocol Interfaces
│   │   ├── App.tsx                      # Root Application Controller & State Orchestrator
│   │   └── index.css                    # Windows 11 Fluent Design System (Light & Dark Themes)
│   └── package.json
│
├── FileConverter.Core/                  # [LAYER 2: BUSINESS LOGIC LAYER]
│   ├── Models/
│   │   ├── ConversionRegistry.cs        # Known formats and which targets make sense for each
│   │   ├── FormatPath.cs                # File extensions, including compound ones such as .tar.gz
│   │   └── *Dto.cs, IpcMessage.cs       # Requests, results, progress and IPC payloads
│   ├── Interfaces/
│   │   └── IFileConverter.cs, ...       # One contract for every conversion engine
│   └── Services/
│       ├── ConversionOrchestrator.cs    # Picks a route, runs it, checks the result, publishes the files
│       └── OutputValidator.cs           # Rejects files that are not really in the requested format
│
└── FileConverter.Infrastructure/        # [LAYER 3: DATA & INFRASTRUCTURE LAYER]
    ├── Converters/                      # The conversion engines (see below)
    ├── Documents/                       # Readers and writers for documents, tables, e-books and slides
    ├── Office/                          # Shared, hidden Word, Excel and PowerPoint sessions
    ├── Cli/                             # Finds and runs external tools
    ├── FileSystem/
    └── Services/                        # PDF merge and split
```

---

## 2. Conversions

The app only offers a conversion when something on the computer can do it, so the list adapts to what is installed.
Every result is checked before it is saved, and existing files are never overwritten.

| Source | Targets | Engine |
| :--- | :--- | :--- |
| **Documents**: `docx` `doc` `docm` `odt` `rtf` `txt` `log` `md` `html` `epub` `fb2` `tex` | `pdf` `docx` `doc` `odt` `rtf` `txt` `md` `html` `epub` `tex`, page images, tables to `xlsx`/`csv` | Microsoft Word when installed, otherwise built in; Edge prints web content to PDF |
| **PDF** | The same, plus `pptx` (one picture per slide). Scanned pages are read with text recognition | Microsoft Word, PdfPig, Windows PDF renderer and OCR |
| **Spreadsheets and data**: `xlsx` `xls` `xlsm` `xlsb` `ods` `csv` `tsv` `json` `jsonl` `xml` `yaml` | `xlsx` `xls` `ods` `csv` `tsv` `json` `xml` `yaml` `html` `md` `txt` `pdf` | Built in (ExcelDataReader, ClosedXML); Microsoft Excel for `xls`, `ods` and PDF |
| **Presentations**: `pptx` `ppt` `pptm` `odp` | `pdf` `pptx` `ppt` `odp` `png` `jpg` `html` `docx` `txt` `md` | Microsoft PowerPoint; text-only formats are built in |
| **Images**: `png` `jpg` `webp` `avif` `heic` `gif` `tiff` `bmp` `ico` `svg` `psd` camera RAW and more | `png` `jpg` `webp` `avif` `gif` `tiff` `bmp` `ico` `svg` `psd` `tga` `dds` `jp2` `pdf`, `txt` (text recognition), `gif` to `mp4` | Magick.NET |
| **Audio and video** | `mp3` `wav` `flac` `m4a` `aac` `wma` `mp4` `wmv` `gif` `webp` | Windows media; [FFmpeg](https://ffmpeg.org) adds `ogg` `opus` `mkv` `webm` `mov` `avi` and more |
| **3D models**: `obj` `stl` `gltf` `glb` `ply` `dae` `3ds` `3mf` `fbx` | `obj` `stl` `gltf` `glb` `ply` `dae` `3ds` `3mf` | Assimp; Blender for `blend` and `fbx` output |
| **Archives**: `zip` `7z` `rar` `tar` `tar.gz` `tar.bz2` `tar.xz` `iso` | `zip` `7z` `tar` `tar.gz` `tar.bz2` `tar.xz` | Built in, 7-Zip and Windows tar |
| **Merge** any mix of files | One `pdf` | PdfSharpCore |
| **Split** a `pdf` | Single pages or ranges such as `1-3, 5, 8-` | PdfSharpCore |

LibreOffice and Pandoc are used when installed, which covers computers without Microsoft Office.
Tools can be on `PATH`, in their usual install folder, or in a `tools` folder next to the app.

---

## 3. How the Frontend Bridges with the Backend

1. **Host Container:** The C# desktop application initializes Microsoft Edge WebView2 inside a native WPF window shell (`MainWindow.xaml`).
2. **Asset Serving (No External Web Server):** In production, WebView2 maps `https://app.assets/` directly to the compiled React bundle inside `wwwroot/` via `SetVirtualHostNameToFolderMapping`. No external localhost ports or security firewall prompts required.
3. **Bidirectional IPC:**
   - **Frontend to Backend:**
     ```typescript
     window.chrome.webview.postMessage(JSON.stringify({ id, action, payload }));
     ```
   - **Backend to Frontend:**
     ```csharp
     MainWebView.CoreWebView2.PostWebMessageAsJson(jsonString);
     ```
   The `nativeBridge.ts` module wraps this into typed `async/await` Promises with correlation IDs.
4. **Native Windows Dialogs:** Clicking "Browse Files" or "Save to..." dispatches to `INativeDialogService`, invoking native Windows 11/10 `OpenFileDialog` and `OpenFolderDialog` dialogs with multi-select support.
5. **Native OS Drag-and-Drop:** Dragging files onto the drop zone or directly onto the native desktop window border automatically intercepts `DataFormats.FileDrop` and populates the queue.

---

## 4. Building the Standalone Executable (.exe)

### Option A: 1-Click Build Script
Double-click `build.bat` in the root folder. It compiles the React TypeScript client, builds the .NET solution, and outputs the desktop application to `./ReleaseBuild/FileConverter.Desktop.exe`, with a copy in the root folder.

### Option B: Manual CLI Build
```bash
# 1. Build React UI
cd client
npm install
npm run build
cd ..

# 2. Compile .NET Solution
dotnet build FileConverter.sln -c Release

# 3. Publish Standalone Single-File Executable
dotnet publish FileConverter.Desktop/FileConverter.Desktop.csproj \
  -r win-x64 \
  -c Release \
  -p:PublishSingleFile=true \
  --self-contained false \
  -o ./dist
```

To create a **100% self-contained** executable (which includes the .NET runtime so end-users don't need .NET installed):
```bash
dotnet publish FileConverter.Desktop/FileConverter.Desktop.csproj \
  -r win-x64 \
  -c Release \
  -p:PublishSingleFile=true \
  --self-contained true \
  -p:IncludeNativeLibrariesForSelfExtract=true \
  -o ./dist-standalone
```

---

## 5. Development Workflow (Hot-Reload)

To run the application with live React hot-reloading:
1. Start the Vite dev server:
   ```bash
   cd client
   npm run dev
   ```
2. In a second terminal, launch the desktop app:
   ```bash
   dotnet run --project FileConverter.Desktop/FileConverter.Desktop.csproj
   ```
   The C# desktop app automatically detects the running Vite dev server at `http://localhost:5173` and loads it directly with instant hot-module replacement (HMR).
   *(Or simply run `run-dev.bat` which launches both automatically!)*
