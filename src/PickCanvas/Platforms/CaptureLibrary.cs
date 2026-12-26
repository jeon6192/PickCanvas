using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace PickCanvas
{
    // 캡처 보관소. 기존 Windows의 index.json(PascalCase)과 UUID.png 배치를 그대로 쓴다.
    // 보관 원본은 편집·저장 실패로 지우지 않고, 손상된 index는 덮어쓰지 않는다.
    public sealed class CaptureLibrary
    {
        const long MaxIndexBytes = 2 * 1024 * 1024;
        static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
        };
        readonly object gate = new object();
        readonly string directory;
        List<CaptureRecord> records;
        public string DirectoryPath
        {
            get { return directory; }
        }
        public string IndexPath
        {
            get { return Path.Combine(directory, "index.json"); }
        }

        public CaptureLibrary(string directory)
        {
            if (String.IsNullOrWhiteSpace(directory))
                throw new ArgumentException("보관 폴더가 필요합니다.");
            this.directory = Path.GetFullPath(directory);
        }

        public CaptureRecord[] Records
        {
            get
            {
                lock (gate)
                {
                    EnsureLoaded();
                    return records.Select(CloneRecord).ToArray();
                }
            }
        }

        static CaptureRecord CloneRecord(CaptureRecord r)
        {
            return new CaptureRecord
            {
                Id = r.Id,
                Title = r.Title,
                CreatedUtc = r.CreatedUtc,
                Width = r.Width,
                Height = r.Height,
                SavedPath = r.SavedPath,
                ImagePath = r.ImagePath,
            };
        }

        public void Rename(string recordId, string title)
        {
            if (String.IsNullOrWhiteSpace(title) || title.Trim().Length > 200)
                throw new ArgumentException("캡처 이름은 1~200자로 입력하십시오.");
            lock (gate)
            {
                EnsureLoaded();
                List<CaptureRecord> next = records.Select(CloneRecord).ToList();
                CaptureRecord record = next.FirstOrDefault(x =>
                    String.Equals(x.Id, recordId, StringComparison.OrdinalIgnoreCase)
                );
                if (record == null)
                    throw new InvalidDataException("이름을 바꿀 보관 캡처를 찾을 수 없습니다.");
                record.Title = title.Trim();
                Persist(next);
            }
        }

        public string[] RemoveMany(IEnumerable<string> ids)
        {
            if (ids == null)
                throw new ArgumentNullException("ids");
            HashSet<string> requested = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string value in ids)
            {
                Guid id;
                if (!Guid.TryParseExact(value, "D", out id))
                    throw new ArgumentException("삭제할 캡처 ID는 UUID 형식이어야 합니다.");
                requested.Add(id.ToString("D"));
            }
            lock (gate)
            {
                EnsureLoaded();
                List<CaptureRecord> removed = records.Where(x => requested.Contains(x.Id)).ToList();
                if (removed.Count == 0)
                    return new string[0];
                // index 교체가 실패하면 메모리 목록과 PNG 모두 기존 상태를 유지한다.
                Persist(records.Where(x => !requested.Contains(x.Id)).ToList());
                List<string> warnings = new List<string>();
                foreach (CaptureRecord record in removed)
                {
                    string path = Path.Combine(directory, record.Filename);
                    try
                    {
                        if (Directory.Exists(path))
                            throw new IOException("보관 이미지 경로가 폴더입니다.");
                        if (File.Exists(path))
                        {
                            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                                throw new IOException("보관 이미지 링크는 삭제하지 않았습니다.");
                            File.Delete(path);
                        }
                    }
                    catch (IOException e)
                    {
                        warnings.Add("보관 목록은 정리했으나 PNG를 삭제하지 못했습니다: " + path + " · " + e.Message);
                    }
                    catch (UnauthorizedAccessException e)
                    {
                        warnings.Add("보관 목록은 정리했으나 PNG를 삭제하지 못했습니다: " + path + " · " + e.Message);
                    }
                }
                return warnings.ToArray();
            }
        }

        // 가져오기는 기존 순서/메타데이터를 유지하고 새 UUID만 뒤에 추가한다.
        internal int MergeImported(
            IReadOnlyList<CaptureRecord> incoming,
            Action<CaptureRecord, string> copyOrCompare,
            System.Threading.CancellationToken cancellation = default
        )
        {
            lock (gate)
            {
                EnsureLoaded();
                List<CaptureRecord> next = records.Select(CloneRecord).ToList();
                HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int added = 0;
                if (
                    next.Count
                        + incoming.Count(x =>
                            !next.Any(y => String.Equals(x.Id, y.Id, StringComparison.OrdinalIgnoreCase))
                        )
                    > 10000
                )
                    throw new IOException("가져온 캡처를 포함한 목록이 10000건을 초과합니다.");
                Directory.CreateDirectory(directory);
                foreach (CaptureRecord record in incoming)
                {
                    if (!Guid.TryParseExact(record.Id, "D", out _) || !seen.Add(record.Id))
                        throw new InvalidDataException("이전 캡처 UUID가 중복되거나 올바르지 않습니다.");
                    ValidateDimensions(record.Width, record.Height);
                    CaptureRecord existing = next.FirstOrDefault(x =>
                        String.Equals(x.Id, record.Id, StringComparison.OrdinalIgnoreCase)
                    );
                    if (existing != null && (existing.Width != record.Width || existing.Height != record.Height))
                        throw new InvalidDataException("같은 UUID의 캡처 크기가 충돌합니다. 기존 파일은 유지됩니다.");
                    copyOrCompare(record, Path.Combine(directory, (existing ?? record).Filename));
                    if (existing == null)
                    {
                        next.Add(CloneRecord(record));
                        added++;
                    }
                }
                cancellation.ThrowIfCancellationRequested();
                if (added > 0)
                    Persist(next);
                return added;
            }
        }

        void Persist(List<CaptureRecord> next)
        {
            if (next.Count > 10000)
                throw new IOException("캡처 보관 목록이 가득 찼습니다.");
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(next, JsonOptions);
            if (json.Length > MaxIndexBytes)
                throw new IOException("캡처 보관 목록이 너무 큽니다.");
            Directory.CreateDirectory(directory);
            AtomicWrite(IndexPath, json, true);
            records = next;
        }

        void EnsureLoaded()
        {
            if (records != null)
                return;
            List<CaptureRecord> loaded = new List<CaptureRecord>();
            if (File.Exists(IndexPath))
            {
                if (new FileInfo(IndexPath).Length > MaxIndexBytes)
                    throw new InvalidDataException("캡처 보관 목록이 너무 큽니다. 기존 파일은 유지됩니다.");
                try
                {
                    loaded = JsonSerializer.Deserialize<List<CaptureRecord>>(File.ReadAllBytes(IndexPath), JsonOptions);
                }
                catch (JsonException e)
                {
                    throw new InvalidDataException(
                        "캡처 보관 목록이 손상되었습니다. 기존 파일은 유지됩니다. " + e.Message
                    );
                }
                if (loaded == null || loaded.Count > 10000)
                    throw new InvalidDataException("캡처 보관 목록이 올바르지 않습니다.");
                HashSet<string> ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (CaptureRecord record in loaded)
                {
                    Guid id;
                    if (record == null || !Guid.TryParseExact(record.Id, "D", out id) || !ids.Add(record.Id))
                        throw new InvalidDataException("캡처 보관 ID가 올바르지 않습니다. 기존 파일은 유지됩니다.");
                    ValidateDimensions(record.Width, record.Height);
                    record.ImagePath = Path.Combine(directory, record.Filename);
                }
            }
            records = loaded;
        }

        internal static void ValidateDimensions(int width, int height)
        {
            if (
                width < 1
                || height < 1
                || width > ImageLimits.MaxDimension
                || height > ImageLimits.MaxDimension
                || (long)width * height * 4 > ImageLimits.MaxRasterBytes
            )
                throw new InvalidDataException("캡처 크기는 최대 변 12000픽셀, 이미지 128MiB 이하여야 합니다.");
        }

        public Raster LoadImage(CaptureRecord record)
        {
            if (record == null)
                throw new ArgumentNullException("record");
            lock (gate)
            {
                EnsureLoaded();
                CaptureRecord stored = records.FirstOrDefault(x => x.Id == record.Id);
                if (stored == null)
                    throw new InvalidDataException("보관된 캡처를 찾을 수 없습니다.");
                string path = Path.Combine(directory, stored.Filename);
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("보관 이미지 링크는 열 수 없습니다.");
                if (new FileInfo(path).Length > ImageLimits.MaxRasterBytes + 1024 * 1024)
                    throw new InvalidDataException("보관 이미지가 너무 큽니다.");
                Raster image = PngCodec.Decode(File.ReadAllBytes(path));
                ValidateDimensions(image.W, image.H);
                return image;
            }
        }

        // PNG에는 각 행의 filter byte와 zlib/IDAT 포장만 추가된다. 출력 길이는 이 고정 용량을 넘을 수 없게 한다.
        // 압축기의 예측만 믿고 MemoryStream 자동 성장/ToArray를 무제한 허용하지 않는다.
        static int StorePngCapacity(Raster image)
        {
            long filtered = checked((long)ImageLimits.ByteCount(image.W, image.H) + image.H);
            long deflate = checked(filtered + (filtered + 7) / 8 + (filtered + 63) / 64 + 64);
            return checked((int)(57 + deflate + 12 * ((deflate + 65535) / 65536)));
        }

        internal static long StoreWorkingBytes(Raster image)
        {
            // 고정 PNG 배열 + ToArray 최대 길이, 한 행, 64KiB IDAT, zlib/pipe/파일의 고정 작업 여유.
            return checked(2L * StorePngCapacity(image) + (long)image.W * 4 + 1 + 64 * 1024 + 1024 * 1024);
        }

        internal CaptureCompletedEventArgs Store(
            Raster image,
            CaptureKind kind,
            CaptureSettings settings,
            string admissionWarning = null
        )
        {
            ValidateDimensions(image.W, image.H);
            CaptureRecord record = new CaptureRecord
            {
                Id = Guid.NewGuid().ToString("D"),
                Title = "캡처 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"),
                CreatedUtc = DateTime.UtcNow.ToString("o"),
                Width = image.W,
                Height = image.H,
            };
            List<string> warnings = new List<string>();
            CaptureCompletedEventArgs result = new CaptureCompletedEventArgs
            {
                Image = image,
                Record = record,
                Kind = kind,
                ActivateRequested = settings.ActivateAfterCapture,
            };
            if (admissionWarning != null)
            {
                result.Warnings = new[] { admissionWarning + " 이미지는 현재 탭에서 저장할 수 있습니다." };
                return result;
            }
            byte[] png;
            try
            {
                byte[] buffer = new byte[StorePngCapacity(image)];
                using MemoryStream output = new MemoryStream(buffer, 0, buffer.Length, true, true);
                output.SetLength(0);
                PngCodec.EncodeTo(image, output);
                png = output.ToArray();
            }
            catch (Exception e)
            {
                result.Warnings = new[] { "PNG 변환 실패: " + e.Message + " 이미지는 현재 탭에서 저장할 수 있습니다." };
                return result;
            }
            if (settings.AutoSave)
            {
                try
                {
                    if (
                        String.IsNullOrWhiteSpace(settings.AutoSaveDirectory)
                        || !Directory.Exists(settings.AutoSaveDirectory)
                    )
                        throw new IOException("선택한 자동 저장 폴더가 없습니다.");
                    string path = Path.Combine(
                        settings.AutoSaveDirectory,
                        "PickCanvas_" + DateTime.UtcNow.ToString("yyyy-MM-dd_HH-mm-ss-fff") + "_" + record.Filename
                    );
                    AtomicWrite(path, png, false);
                    record.SavedPath = path;
                    result.RecoveryPath = path;
                }
                catch (Exception e)
                {
                    warnings.Add("자동 저장 실패: " + e.Message);
                }
            }
            lock (gate)
            {
                string cached = Path.Combine(directory, record.Filename);
                try
                {
                    Directory.CreateDirectory(directory);
                    // 목록이 손상되어도 새 PNG를 먼저 보존한다. 기존 목록과 파일은 덮어쓰지 않는다.
                    AtomicWrite(cached, png, false);
                    result.RecoveryPath = cached;
                    record.ImagePath = cached;
                    EnsureLoaded();
                    List<CaptureRecord> next = new List<CaptureRecord>(records);
                    next.Add(CloneRecord(record));
                    Persist(next);
                    result.LibraryIndexed = true;
                }
                catch (Exception e)
                {
                    warnings.Add("캡처 보관 실패: " + e.Message + " 이미지는 현재 탭에서 저장할 수 있습니다.");
                }
            }
            result.Warnings = warnings.ToArray();
            return result;
        }

        internal static void AtomicWrite(string target, byte[] bytes, bool replace)
        {
            string staging = Path.Combine(
                Path.GetDirectoryName(Path.GetFullPath(target)),
                ".pickcanvas-" + Guid.NewGuid().ToString("N") + ".tmp"
            );
            try
            {
                using (
                    FileStream output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None)
                )
                {
                    output.Write(bytes, 0, bytes.Length);
                    output.Flush(true);
                }
                if (replace)
                    File.Move(staging, target, true);
                else
                    File.Move(staging, target);
            }
            finally
            {
                if (File.Exists(staging))
                    File.Delete(staging);
            }
        }
    }
}
