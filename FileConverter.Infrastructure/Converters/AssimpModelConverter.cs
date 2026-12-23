using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;
using Assimp;
using CliWrap;
using FileConverter.Core.Interfaces;
using FileConverter.Core.Models;

namespace FileConverter.Infrastructure.Converters;

public class AssimpModelConverter : IFileConverter
{
    private static readonly HashSet<string> Sources = new() { "obj", "stl", "gltf", "glb", "ply", "fbx", "dae", "3ds", "3mf" };

    // Exact exporter ids: matching on the extension alone picks the obsolete glTF 1.0 writer.
    private static readonly Dictionary<string, string> Exporters = new()
    {
        ["obj"] = "obj", ["stl"] = "stlb", ["ply"] = "plyb", ["dae"] = "collada", ["3ds"] = "3ds", ["gltf"] = "gltf2", ["glb"] = "gltf2", ["3mf"] = "3mf"
    };

    private readonly IBinaryLocator _binaryLocator;

    public AssimpModelConverter(IBinaryLocator binaryLocator) => _binaryLocator = binaryLocator;

    public string Name => "Assimp 3D engine";
    public int Priority => 80;
    public bool IsAvailable() => true;

    public bool CanConvert(string sourceExtension, string targetExtension)
    {
        if (sourceExtension == targetExtension) return false;
        if (NeedsBlender(sourceExtension, targetExtension))
        {
            return _binaryLocator.IsBinaryAvailable("blender") &&
                   (sourceExtension is "blend" or "obj" or "stl" or "ply" or "gltf" or "glb") &&
                   (targetExtension is "fbx" or "obj" or "stl" or "ply" or "glb" or "gltf");
        }
        return Sources.Contains(sourceExtension) && Exporters.ContainsKey(targetExtension);
    }

    private static bool NeedsBlender(string source, string target) => source == "blend" || target == "fbx";

    public async Task<IReadOnlyList<string>> ConvertAsync(
        string sourcePath, string targetExtension, string outputDir, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        var source = FormatPath.GetExtension(sourcePath);
        var output = Path.Combine(outputDir, $"{FormatPath.GetBaseName(sourcePath)}.{targetExtension}");

        if (NeedsBlender(source, targetExtension)) await RunBlenderAsync(sourcePath, source, output, targetExtension, ct);
        else await Task.Run(() => RunAssimp(sourcePath, output, targetExtension), ct);
        return new[] { output };
    }

    private static void RunAssimp(string sourcePath, string output, string target)
    {
        using var context = new AssimpContext();
        var scene = context.ImportFile(sourcePath, PostProcessSteps.Triangulate | PostProcessSteps.GenerateNormals | PostProcessSteps.JoinIdenticalVertices);
        if (scene is not { MeshCount: > 0 }) throw new InvalidDataException("No 3D geometry was found in this file.");

        if (target != "glb")
        {
            if (!context.ExportFile(scene, output, Exporters[target])) throw new InvalidOperationException("The 3D model could not be exported.");
            return;
        }

        // The bundled library only writes glTF 2.0 as separate files, so pack them into one .glb here.
        var work = Directory.CreateTempSubdirectory("FileConverter_glb");
        try
        {
            var gltf = Path.Combine(work.FullName, "model.gltf");
            if (!context.ExportFile(scene, gltf, "gltf2")) throw new InvalidOperationException("The 3D model could not be exported.");
            PackGlb(gltf, output);
        }
        finally { work.Delete(true); }
    }

    private static void PackGlb(string gltfPath, string output)
    {
        var json = JsonNode.Parse(File.ReadAllText(gltfPath))!.AsObject();
        var buffers = json["buffers"]!.AsArray();
        if (buffers.Count != 1) throw new InvalidOperationException("Unexpected 3D buffer layout.");

        var uri = buffers[0]!["uri"]!.GetValue<string>();
        var binary = uri.StartsWith("data:")
            ? Convert.FromBase64String(uri[(uri.IndexOf(',') + 1)..])
            : File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(gltfPath)!, Uri.UnescapeDataString(uri)));
        buffers[0]!.AsObject().Remove("uri");

        static byte[] Pad(byte[] data, byte filler)
        {
            var padded = new byte[(data.Length + 3) / 4 * 4];
            Array.Fill(padded, filler);
            data.CopyTo(padded, 0);
            return padded;
        }

        var jsonChunk = Pad(Encoding.UTF8.GetBytes(json.ToJsonString()), 0x20);
        var binaryChunk = Pad(binary, 0);

        using var stream = File.Create(output);
        void Write(uint value)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(b, value);
            stream.Write(b);
        }
        Write(0x46546C67); // "glTF"
        Write(2);
        Write((uint)(12 + 8 + jsonChunk.Length + 8 + binaryChunk.Length));
        Write((uint)jsonChunk.Length);
        Write(0x4E4F534A); // "JSON"
        stream.Write(jsonChunk);
        Write((uint)binaryChunk.Length);
        Write(0x004E4942); // "BIN"
        stream.Write(binaryChunk);
    }

    private async Task RunBlenderAsync(string sourcePath, string source, string output, string target, CancellationToken ct)
    {
        // Paths are passed as arguments, not pasted into the script, so quotes in file names are harmless.
        var import = source switch
        {
            "blend" => "bpy.ops.wm.open_mainfile(filepath=src)",
            "obj" => "bpy.ops.wm.obj_import(filepath=src)",
            "stl" => "bpy.ops.wm.stl_import(filepath=src)",
            "ply" => "bpy.ops.wm.ply_import(filepath=src)",
            _ => "bpy.ops.import_scene.gltf(filepath=src)"
        };
        var export = target switch
        {
            "obj" => "bpy.ops.wm.obj_export(filepath=dst)",
            "stl" => "bpy.ops.wm.stl_export(filepath=dst)",
            "ply" => "bpy.ops.wm.ply_export(filepath=dst)",
            "fbx" => "bpy.ops.export_scene.fbx(filepath=dst)",
            "gltf" => "bpy.ops.export_scene.gltf(filepath=dst, export_format='GLTF_SEPARATE')",
            _ => "bpy.ops.export_scene.gltf(filepath=dst, export_format='GLB')"
        };
        var script = $"import bpy, sys; src, dst = sys.argv[-2:]; bpy.ops.wm.read_factory_settings(use_empty=True); {import}; {export}";

        await CliWrap.Cli.Wrap(_binaryLocator.GetBinaryPathOrThrow("blender"))
            .WithArguments(a => a.Add("--background").Add("--python-exit-code").Add("1").Add("--python-expr").Add(script)
                .Add("--").Add(Path.GetFullPath(sourcePath)).Add(Path.GetFullPath(output)))
            .ExecuteAsync(ct);
    }
}
