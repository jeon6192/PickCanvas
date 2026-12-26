using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;

string mode = args[0],
    repo = Path.GetFullPath(args[1]),
    cross = Path.Combine(repo, "src", "PickCanvas");
string Hash(string path)
{
    using var input = File.OpenRead(path);
    return Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant();
}
object Record(string file, string root) =>
    new
    {
        path = Path.GetRelativePath(root, file).Replace('\\', '/'),
        sha256 = Hash(file),
        bytes = new FileInfo(file).Length,
    };
string[] Sources()
{
    using var policy = JsonDocument.Parse(File.ReadAllText(Path.Combine(repo, "build/input-policy.json")));
    var files = new HashSet<string>(StringComparer.Ordinal);
    foreach (var rule in policy.RootElement.GetProperty("roots").EnumerateArray())
    {
        string basePath = Path.Combine(repo, rule.GetProperty("path").GetString());
        var extensions = rule.GetProperty("extensions")
            .EnumerateArray()
            .Select(p => p.GetString())
            .ToHashSet(StringComparer.Ordinal);
        var preserved = rule.GetProperty("includeDirectories").EnumerateArray().Select(p => p.GetString()).ToArray();
        var excluded = rule.GetProperty("excludeDirectories")
            .EnumerateArray()
            .Select(p => p.GetString())
            .ToHashSet(StringComparer.Ordinal);
        if ((File.GetAttributes(basePath) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Input root link: " + basePath);
        var pending = new Queue<string>();
        pending.Enqueue(basePath);
        while (pending.Count > 0)
            foreach (string path in Directory.GetFileSystemEntries(pending.Dequeue()))
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Input link: " + path);
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if (!excluded.Contains(Path.GetFileName(path)))
                        pending.Enqueue(path);
                    continue;
                }
                string relative = Path.GetRelativePath(basePath, path).Replace('\\', '/');
                if (
                    preserved.Any(p => relative.StartsWith(p + "/", StringComparison.Ordinal))
                    || extensions.Contains(Path.GetExtension(path).ToLowerInvariant())
                )
                    files.Add(path);
            }
    }
    foreach (var relative in policy.RootElement.GetProperty("files").EnumerateArray())
    {
        string path = Path.Combine(repo, relative.GetString());
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Input link: " + path);
        files.Add(path);
    }
    return files.OrderBy(p => p, StringComparer.Ordinal).ToArray();
}
if (mode == "inputs")
{
    using var licenses = JsonDocument.Parse(File.ReadAllText(Path.Combine(cross, "Licenses/sources.json")));
    using var locked = JsonDocument.Parse(File.ReadAllText(Path.Combine(cross, "packages.lock.json")));
    var known = licenses
        .RootElement.GetProperty("packages")
        .EnumerateArray()
        .Select(p => p.GetProperty("package").GetString())
        .ToHashSet(StringComparer.OrdinalIgnoreCase);
    foreach (var framework in locked.RootElement.GetProperty("dependencies").EnumerateObject())
    foreach (var package in framework.Value.EnumerateObject())
        if (!known.Contains(package.Name + "/" + package.Value.GetProperty("resolved").GetString()))
            throw new IOException("Missing package license: " + package.Name);
    var records = licenses
        .RootElement.GetProperty("sources")
        .EnumerateArray()
        .Concat(
            licenses
                .RootElement.GetProperty("packages")
                .EnumerateArray()
                .SelectMany(p => p.GetProperty("files").EnumerateArray())
        );
    foreach (var r in records)
        if (
            Hash(Path.Combine(cross, "Licenses", r.GetProperty("path").GetString()))
            != r.GetProperty("sha256").GetString()
        )
            throw new IOException("License hash mismatch");
    Console.Write(JsonSerializer.Serialize(Sources().Select(p => Record(p, repo))));
    return;
}
if (mode == "move")
{
    Directory.CreateDirectory(Path.GetDirectoryName(args[3]));
    Directory.Move(args[2], args[3]);
    return;
}
if (mode == "copy")
{
    File.Copy(args[2], args[3], false);
    return;
}
if (mode == "symbols")
{
    string staging = Path.GetFullPath(args[2]);
    if (!staging.StartsWith(Path.Combine(repo, ".tools") + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        throw new IOException("Symbol target outside staging");
    foreach (
        string file in Directory
            .GetFiles(staging, "*", SearchOption.AllDirectories)
            .Where(p => p.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase))
    )
        File.Delete(file);
    return;
}
if (mode == "apphost")
{
    Microsoft.NET.HostModel.AppHost.HostWriter.CreateAppHost(args[2], args[3], "../Resources/runtime/PickCanvas.dll");
    return;
}
string root = args[2],
    payload = Path.Combine(root, "PickCanvas.app/Contents/Resources/runtime"),
    dll = Path.Combine(payload, "PickCanvas.dll"),
    entry = Path.Combine(root, "PickCanvas.app/Contents/MacOS/PickCanvas");
var plist = XDocument
    .Load(Path.Combine(root, "PickCanvas.app/Contents/Info.plist"))
    .Root.Element("dict")
    .Elements()
    .ToArray();
int versionKey = Array.FindIndex(plist, e => e.Name == "key" && e.Value == "CFBundleVersion");
string bundleVersion = versionKey >= 0 && versionKey + 1 < plist.Length ? plist[versionKey + 1].Value : "";
if (
    !System.Text.RegularExpressions.Regex.IsMatch(bundleVersion, @"^[0-9]+(\.[0-9]+){0,2}$")
    || bundleVersion != args[3].Split('-')[0]
)
    throw new IOException("CFBundleVersion format/project mismatch");
var files = Directory
    .GetFiles(root, "*", SearchOption.AllDirectories)
    .Where(p => Path.GetRelativePath(root, p) != "build-manifest.json")
    .OrderBy(p => p, StringComparer.Ordinal)
    .ToArray();
using var cursorGate = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "capture-cursor-gate.json")));
if (
    cursorGate.RootElement.GetProperty("status").GetString() != "pass"
    || cursorGate.RootElement.GetProperty("helperSHA256").GetString()
        != Hash(Path.Combine(root, "PickCanvas.app/Contents/Helpers/pickcanvas-capture"))
)
    throw new IOException("Native cursor gate mismatch");
var freezeGate = cursorGate.RootElement.GetProperty("observed").GetProperty("freezeGate");
if (
    freezeGate.GetProperty("status").GetString() != "pass"
    || freezeGate.GetProperty("contract").GetString() != "mac-region-freeze-v1"
)
    throw new IOException("Native frozen region gate mismatch");
using var headlessContracts = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "headless-contracts.json")));
if (
    headlessContracts.RootElement.GetProperty("status").GetString() != "pass"
    || headlessContracts.RootElement.GetProperty("assemblySHA256").GetString() != Hash(dll)
)
    throw new IOException("Headless contracts mismatch");
var manifest = new
{
    schema = 4,
    app = "PickCanvas",
    channel = "production",
    version = args[3],
    bundleVersion,
    assemblyVersion = AssemblyName.GetAssemblyName(dll).Version.ToString(),
    fileVersion = FileVersionInfo.GetVersionInfo(dll).FileVersion,
    runtime = args[4],
    framework = "net10.0",
    avalonia = "12.1.4",
    selfContained = true,
    sdk = "10.0.402",
    inputs = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(args[5])),
    files = files.Select(p => Record(p, root)),
    binarySHA256 = Hash(entry),
    assemblySHA256 = Hash(dll),
    helperSHA256 = Hash(Path.Combine(root, "PickCanvas.app/Contents/Helpers/pickcanvas-capture")),
    signing = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(root, "signing.json"))),
    captureCursorGate = cursorGate.RootElement.Clone(),
    headlessContracts = headlessContracts.RootElement.Clone(),
    verification = new
    {
        compilation = "pass",
        nativeHelperCompilation = "pass",
        bundleSignature = "pass",
        nativeCaptureCursor = "pass",
        osExecution = "not-run-by-build",
        capturePermission = "not-run-by-build",
        physicalIME = "not-run-by-build",
    },
    userDataIncluded = false,
};
File.WriteAllText(
    Path.Combine(root, "build-manifest.json"),
    JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true })
);
if (args.Length > 6)
{
    using var zip = ZipFile.OpenRead(args[6]);
    var expected = Directory
        .GetFiles(root, "*", SearchOption.AllDirectories)
        .Where(p => p.Contains("PickCanvas.app/", StringComparison.Ordinal))
        .Select(p => Path.GetRelativePath(root, p).Replace('\\', '/'))
        .OrderBy(p => p, StringComparer.Ordinal)
        .ToArray();
    var actual = zip
        .Entries.Where(e => !e.FullName.EndsWith('/'))
        .Select(e => e.FullName)
        .OrderBy(p => p, StringComparer.Ordinal)
        .ToArray();
    if (!expected.SequenceEqual(actual))
        throw new IOException("Mac ZIP allowlist mismatch");
    foreach (var e in zip.Entries.Where(e => !e.FullName.EndsWith('/')))
    {
        using var stream = e.Open();
        if (Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant() != Hash(Path.Combine(root, e.FullName)))
            throw new IOException("Mac ZIP hash mismatch: " + e.FullName);
    }
}
