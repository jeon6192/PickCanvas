using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;

namespace PickCanvas
{
    internal static class MacLegacyImport
    {
        const string Marker = "mac-legacy-import-v1.json";
        internal const long DiskLimit = 512L * 1024 * 1024;
        static readonly uint[] CrcTable = MakeCrc();

        static uint[] MakeCrc()
        {
            uint[] table = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                uint c = n;
                for (int k = 0; k < 8; k++)
                    c = (c & 1) != 0 ? 0xedb88320u ^ (c >> 1) : c >> 1;
                table[n] = c;
            }
            return table;
        }

        internal static void CheckPath(string profile, string path)
        {
            string root = Path.GetFullPath(profile),
                full = Path.GetFullPath(path);
            if (full != root && !full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidDataException("가져오기 경로가 프로필 밖에 있습니다.");
            for (string current = full; current != null; current = Path.GetDirectoryName(current))
            {
                if (
                    (File.Exists(current) || Directory.Exists(current))
                    && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0
                )
                    throw new InvalidDataException("심볼릭 링크를 통한 가져오기는 지원하지 않습니다.");
                if (current == root)
                    break;
            }
        }

        internal static bool NeedsPrompt(string profile)
        {
            CheckPath(profile, profile);
            string marker = Path.Combine(profile, Marker);
            CheckPath(profile, marker);
            if (File.Exists(marker))
                return false;
            foreach (
                string relative in new[]
                {
                    "Preferences.json",
                    "CaptureOptions.json",
                    Path.Combine("CapturedImages", "index.json"),
                }
            )
            {
                string path = Path.Combine(profile, relative);
                CheckPath(profile, path);
                if (File.Exists(path))
                    return true;
            }
            return false;
        }

        internal static void Skip(string profile)
        {
            CheckPath(profile, profile);
            Directory.CreateDirectory(profile);
            CaptureLibrary.AtomicWrite(
                Path.Combine(profile, Marker),
                JsonSerializer.SerializeToUtf8Bytes(new { schema = 1, status = "skipped" }),
                false
            );
        }

        static JsonDocument ReadJson(string profile, string path, int cap)
        {
            CheckPath(profile, path);
            using FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > cap)
                throw new InvalidDataException("이전 JSON 파일의 크기 제한을 초과했습니다.");
            byte[] bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            return JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
        }

        static CaptureSettings ReadSettings(string profile, List<string> warnings)
        {
            CaptureSettings result = new CaptureSettings
            {
                ActivateAfterCapture = true,
                ScreenHotkey = new CaptureHotkey(13, 0x36),
                WindowHotkey = new CaptureHotkey(13, 0x37),
                RegionHotkey = new CaptureHotkey(13, 0x38),
            };
            string options = Path.Combine(profile, "CaptureOptions.json"),
                shortcuts = Path.Combine(profile, "Preferences.json");
            if (File.Exists(options))
            {
                using JsonDocument json = ReadJson(profile, options, 16 * 1024);
                JsonElement root = json.RootElement;
                result.AutoCopy = root.GetProperty("copyToClipboard").GetBoolean();
                result.ActivateAfterCapture = root.GetProperty("activateEditor").GetBoolean();
                result.AutoSave = root.GetProperty("autoSave").GetBoolean();
                if (
                    root.TryGetProperty("directory", out JsonElement directory)
                    && directory.ValueKind != JsonValueKind.Null
                )
                    result.AutoSaveDirectory = directory.GetString();
            }
            if (File.Exists(shortcuts))
            {
                using JsonDocument json = ReadJson(profile, shortcuts, 64 * 1024);
                JsonElement array = json.RootElement;
                if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() != 3)
                    throw new InvalidDataException("이전 단축키에는 화면·창·영역 세 항목이 필요합니다.");
                HashSet<int> kinds = new HashSet<int>();
                foreach (JsonElement item in array.EnumerateArray())
                {
                    int kind = item.GetProperty("kind").GetInt32();
                    if (kind < 1 || kind > 3 || !kinds.Add(kind))
                        throw new InvalidDataException("이전 단축키 종류가 잘못되거나 중복되었습니다.");
                    uint carbon = item.GetProperty("modifiers").GetUInt32(),
                        key = item.GetProperty("key").GetUInt32();
                    if ((carbon & ~(256u | 512u | 2048u | 4096u)) != 0)
                        throw new InvalidDataException("이전 단축키의 보조 키가 올바르지 않습니다.");
                    uint mapped = MapKey(key);
                    CaptureHotkey hotkey = new CaptureHotkey
                    {
                        Enabled = item.GetProperty("enabled").GetBoolean(),
                        VirtualKey = mapped,
                        Modifiers =
                            ((carbon & 256) != 0 ? 8u : 0)
                            | ((carbon & 512) != 0 ? 4u : 0)
                            | ((carbon & 2048) != 0 ? 1u : 0)
                            | ((carbon & 4096) != 0 ? 2u : 0),
                    };
                    if (kind == 1)
                        result.ScreenHotkey = hotkey;
                    else if (kind == 2)
                        result.WindowHotkey = hotkey;
                    else
                        result.RegionHotkey = hotkey;
                }
                if (result.ValidateHotkeys(PlatformKind.MacOS).Length > 0)
                {
                    result.ScreenHotkey.Enabled = result.WindowHotkey.Enabled = result.RegionHotkey.Enabled = false;
                    warnings.Add(
                        "현재 형식에서 지원하지 않거나 충돌하는 이전 단축키는 비활성화했습니다. 설정에서 확인하십시오."
                    );
                }
            }
            return result;
        }

        static uint MapKey(uint key)
        {
            uint[] letters =
            {
                0,
                11,
                8,
                2,
                14,
                3,
                5,
                4,
                34,
                38,
                40,
                37,
                46,
                45,
                31,
                35,
                12,
                15,
                1,
                17,
                32,
                9,
                13,
                7,
                16,
                6,
            };
            uint[] digits =  { 29, 18, 19, 20, 21, 23, 22, 26, 28, 25 },
                functions =  { 122, 120, 99, 118, 96, 97, 98, 100, 101, 109, 103, 111 };
            int index = Array.IndexOf(letters, key);
            if (index >= 0)
                return (uint)(0x41 + index);
            index = Array.IndexOf(digits, key);
            if (index >= 0)
                return (uint)(0x30 + index);
            index = Array.IndexOf(functions, key);
            if (index >= 0)
                return (uint)(0x70 + index);
            throw new InvalidDataException("지원하지 않는 이전 단축키입니다.");
        }

        internal static string Import(string profile, CancellationToken cancellation = default)
        {
            try
            {
                return ImportValidated(profile, cancellation);
            }
            catch (Exception ex)
                when (ex is JsonException
                    || ex is KeyNotFoundException
                    || ex is InvalidOperationException
                    || ex is FormatException
                    || ex is OverflowException
                    || ex is ArgumentOutOfRangeException
                )
            {
                throw new InvalidDataException(
                    "이전 자료의 JSON 항목 또는 값이 올바르지 않습니다. 원본은 유지됩니다. " + ex.Message,
                    ex
                );
            }
        }

        static string ImportValidated(string profile, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            CheckPath(profile, profile);
            Directory.CreateDirectory(profile);
            string marker = Path.Combine(profile, Marker);
            CheckPath(profile, marker);
            if (File.Exists(marker))
                return "이전 자료를 이미 처리했습니다.";
            CheckPath(profile, Path.Combine(profile, ".mac-legacy-import.lock"));
            using FileStream lease = new FileStream(
                Path.Combine(profile, ".mac-legacy-import.lock"),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None
            );
            List<string> warnings = new List<string>();
            string settingsPath = Path.Combine(profile, CaptureSettingsStore.FileName);
            CheckPath(profile, settingsPath);
            CaptureSettings settings = File.Exists(settingsPath) ? null : ReadSettings(profile, warnings);
            string legacy = Path.Combine(profile, "CapturedImages"),
                index = Path.Combine(legacy, "index.json"),
                destination = Path.Combine(profile, "captures");
            CheckPath(profile, index);
            CheckPath(profile, destination);
            CheckPath(profile, Path.Combine(destination, "index.json"));
            List<CaptureRecord> incoming = new List<CaptureRecord>();
            if (File.Exists(index))
            {
                using JsonDocument json = ReadJson(profile, index, 2 * 1024 * 1024);
                JsonElement array = json.RootElement;
                if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > 10000)
                    throw new InvalidDataException("이전 캡처 목록은 최대 10000건입니다.");
                HashSet<string> ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (JsonElement item in array.EnumerateArray())
                {
                    string id = item.GetProperty("id").GetString();
                    if (!Guid.TryParseExact(id, "D", out _) || !ids.Add(id))
                        throw new InvalidDataException("이전 캡처 UUID가 잘못되거나 중복되었습니다.");
                    string title = item.GetProperty("title").GetString();
                    if (
                        item.TryGetProperty("customTitle", out JsonElement custom)
                        && custom.ValueKind == JsonValueKind.String
                    )
                        title = custom.GetString();
                    double seconds = item.GetProperty("date").GetDouble();
                    if (!double.IsFinite(seconds))
                        throw new InvalidDataException("이전 캡처 날짜가 올바르지 않습니다.");
                    CaptureRecord record = new CaptureRecord
                    {
                        Id = id,
                        Title = title,
                        CreatedUtc = new DateTimeOffset(2001, 1, 1, 0, 0, 0, TimeSpan.Zero)
                            .AddSeconds(seconds)
                            .ToString("o", CultureInfo.InvariantCulture),
                        Width = item.GetProperty("width").GetInt32(),
                        Height = item.GetProperty("height").GetInt32(),
                    };
                    if (
                        item.TryGetProperty("savedPath", out JsonElement saved)
                        && saved.ValueKind != JsonValueKind.Null
                    )
                        record.SavedPath = saved.GetString();
                    if (title == null || title.Length > 10000)
                        throw new InvalidDataException("이전 캡처 제목이 올바르지 않습니다.");
                    CaptureLibrary.ValidateDimensions(record.Width, record.Height);
                    incoming.Add(record);
                }
            }
            cancellation.ThrowIfCancellationRequested();
            string work = Path.Combine(profile, "mac-legacy-import-work");
            CheckPath(profile, work);
            Directory.CreateDirectory(work);
            long used =
                (
                    Directory.Exists(destination)
                        ? Directory
                            .EnumerateFiles(destination)
                            .Sum(path =>
                            {
                                CheckPath(profile, path);
                                return new FileInfo(path).Length;
                            })
                        : 0
                )
                + Directory
                    .EnumerateFiles(work)
                    .Sum(path =>
                    {
                        CheckPath(profile, path);
                        return new FileInfo(path).Length;
                    });
            CaptureLibrary library = new CaptureLibrary(destination);
            int count = library.MergeImported(
                incoming,
                (record, target) =>
                {
                    cancellation.ThrowIfCancellationRequested();
                    string source = Path.Combine(legacy, record.Filename);
                    CheckPath(profile, source);
                    CheckPath(profile, target);
                    using FileStream input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (input.Length > ImageLimits.MaxRasterBytes + 1024 * 1024)
                        throw new InvalidDataException("이전 PNG 파일이 129 MiB를 초과합니다.");
                    if (used + input.Length + 2 * 1024 * 1024 > DiskLimit)
                        throw new IOException("PNG 검증용 임시 공간을 포함한 512 MiB 가져오기 한도를 초과했습니다.");
                    ValidatePng(input, record, profile, cancellation);
                    input.Position = 0;
                    byte[] hash = SHA256.HashData(input);
                    input.Position = 0;
                    if (File.Exists(target))
                    {
                        using FileStream existing = new FileStream(
                            target,
                            FileMode.Open,
                            FileAccess.Read,
                            FileShare.Read
                        );
                        if (!hash.SequenceEqual(SHA256.HashData(existing)))
                            throw new InvalidDataException(
                                "같은 UUID에 다른 PNG가 있습니다. 기존 파일은 덮어쓰지 않았습니다."
                            );
                        return;
                    }
                    if (used + input.Length + 2 * 1024 * 1024 > DiskLimit)
                        throw new IOException(
                            "가져오기 대상 보관소의 512 MiB 한도를 초과했습니다. 기존 자료는 유지됩니다."
                        );
                    string staging = Path.Combine(
                        destination,
                        ".legacy-import-" + Guid.NewGuid().ToString("N") + ".tmp"
                    );
                    try
                    {
                        using (
                            FileStream output = new FileStream(
                                staging,
                                FileMode.CreateNew,
                                FileAccess.Write,
                                FileShare.None
                            )
                        )
                        {
                            Copy(input, output, cancellation);
                            output.Flush(true);
                        }
                        cancellation.ThrowIfCancellationRequested();
                        File.Move(staging, target);
                        used += input.Length;
                    }
                    finally
                    {
                        if (File.Exists(staging))
                            File.Delete(staging);
                    }
                },
                cancellation
            );
            cancellation.ThrowIfCancellationRequested();
            if (settings != null)
                CaptureSettingsStore.SaveIfMissing(profile, settings);
            cancellation.ThrowIfCancellationRequested();
            CaptureLibrary.AtomicWrite(
                marker,
                JsonSerializer.SerializeToUtf8Bytes(
                    new
                    {
                        schema = 1,
                        status = "imported",
                        count,
                        completedUtc = DateTime.UtcNow,
                    }
                ),
                false
            );
            return $"이전 캡처 {count}개를 추가했습니다. 기존 설정과 원본 파일은 유지했습니다."
                + (warnings.Count == 0 ? "" : "\n" + string.Join("\n", warnings));
        }

        static void Copy(Stream input, Stream output, CancellationToken cancellation)
        {
            byte[] bytes = new byte[64 * 1024];
            int n;
            while ((n = input.Read(bytes, 0, bytes.Length)) > 0)
            {
                cancellation.ThrowIfCancellationRequested();
                output.Write(bytes, 0, n);
            }
        }

        static uint ReadUInt(Stream input)
        {
            Span<byte> bytes = stackalloc byte[4];
            input.ReadExactly(bytes);
            return ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
        }

        static void ValidatePng(FileStream input, CaptureRecord record, string profile, CancellationToken cancellation)
        {
            string temporary = Path.Combine(
                profile,
                "mac-legacy-import-work",
                ".legacy-png-" + Guid.NewGuid().ToString("N") + ".tmp"
            );
            try
            {
                using FileStream compressed = new FileStream(
                    temporary,
                    FileMode.CreateNew,
                    FileAccess.ReadWrite,
                    FileShare.None
                );
                byte[] signature = new byte[8];
                input.ReadExactly(signature);
                if (!signature.SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
                    throw new InvalidDataException("이전 캡처가 PNG가 아닙니다.");
                bool header = false,
                    idat = false,
                    end = false;
                int channels = 0;
                byte[] buffer = new byte[64 * 1024];
                while (input.Position < input.Length)
                {
                    cancellation.ThrowIfCancellationRequested();
                    uint length = ReadUInt(input);
                    byte[] type = new byte[4];
                    input.ReadExactly(type);
                    string name = System.Text.Encoding.ASCII.GetString(type);
                    if (length > input.Length - input.Position - 4 || (!header && name != "IHDR"))
                        throw new InvalidDataException("이전 PNG 청크가 잘못되었습니다.");
                    uint crc = 0xffffffff;
                    foreach (byte value in type)
                        crc = CrcTable[(crc ^ value) & 255] ^ (crc >> 8);
                    if (name == "IHDR")
                    {
                        if (header || length != 13)
                            throw new InvalidDataException("이전 PNG 헤더가 잘못되었습니다.");
                        byte[] data = new byte[13];
                        input.ReadExactly(data);
                        foreach (byte value in data)
                            crc = CrcTable[(crc ^ value) & 255] ^ (crc >> 8);
                        int w = (data[0] << 24) | (data[1] << 16) | (data[2] << 8) | data[3],
                            h = (data[4] << 24) | (data[5] << 16) | (data[6] << 8) | data[7];
                        if (
                            w != record.Width
                            || h != record.Height
                            || data[8] != 8
                            || (data[9] != 2 && data[9] != 6)
                            || data[10] != 0
                            || data[11] != 0
                            || data[12] != 0
                        )
                            throw new InvalidDataException(
                                "이전 PNG의 차원 또는 형식을 지원하지 않습니다. 8비트 RGB/RGBA 비인터레이스 PNG만 가져올 수 있습니다."
                            );
                        channels = data[9] == 6 ? 4 : 3;
                        header = true;
                    }
                    else
                    {
                        long remaining = length;
                        while (remaining > 0)
                        {
                            int n = (int)Math.Min(remaining, buffer.Length);
                            input.ReadExactly(buffer.AsSpan(0, n));
                            for (int i = 0; i < n; i++)
                                crc = CrcTable[(crc ^ buffer[i]) & 255] ^ (crc >> 8);
                            if (name == "IDAT")
                                compressed.Write(buffer, 0, n);
                            remaining -= n;
                            cancellation.ThrowIfCancellationRequested();
                        }
                        if (name == "IDAT")
                            idat = true;
                        if (name == "IEND")
                        {
                            if (length != 0)
                                throw new InvalidDataException("이전 PNG 끝 청크가 잘못되었습니다.");
                            end = true;
                        }
                    }
                    if ((crc ^ 0xffffffff) != ReadUInt(input))
                        throw new InvalidDataException("이전 PNG CRC가 잘못되었습니다.");
                    if (end)
                        break;
                }
                if (!header || !idat || !end || input.Position != input.Length)
                    throw new InvalidDataException("이전 PNG가 잘렸거나 끝에 잘못된 자료가 있습니다.");
                compressed.Position = 0;
                using ZLibStream z = new ZLibStream(compressed, CompressionMode.Decompress, true);
                byte[] row = new byte[record.Width * channels];
                for (int y = 0; y < record.Height; y++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    int filter = z.ReadByte();
                    if (filter < 0 || filter > 4)
                        throw new InvalidDataException("이전 PNG 필터가 잘못되었습니다.");
                    z.ReadExactly(row);
                }
                if (z.ReadByte() != -1)
                    throw new InvalidDataException("이전 PNG 픽셀 자료가 너무 큽니다.");
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }
    }
}
