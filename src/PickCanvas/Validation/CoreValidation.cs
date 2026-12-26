using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;

namespace PickCanvas
{
    // 자체 fixture와 headless Avalonia만 사용한다. 네이티브 창/일반 클립보드/실사용 화면은 사용하지 않는다.
    public static class CoreValidation
    {
        sealed class Results
        {
            internal List<Dictionary<string, object>> Checks = new List<Dictionary<string, object>>();

            internal void Check(string name, Action action)
            {
                Stopwatch watch = Stopwatch.StartNew();
                try
                {
                    action();
                    Checks.Add(
                        new Dictionary<string, object>
                        {
                            { "name", name },
                            { "status", "pass" },
                            { "elapsedMs", watch.ElapsedMilliseconds },
                        }
                    );
                }
                catch (Exception ex)
                {
                    Checks.Add(
                        new Dictionary<string, object>
                        {
                            { "name", name },
                            { "status", "fail" },
                            { "error", ex.GetType().Name + ": " + ex.Message },
                            { "elapsedMs", watch.ElapsedMilliseconds },
                        }
                    );
                }
            }

            internal void Skip(string name, string reason)
            {
                Checks.Add(
                    new Dictionary<string, object>
                    {
                        { "name", name },
                        { "status", "not-run" },
                        { "reason", reason },
                    }
                );
            }
        }

        static void Assert(bool value, string message)
        {
            if (!value)
                throw new InvalidOperationException(message);
        }

        static string Hash(byte[] bytes)
        {
            using (SHA256 hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        static void Reject(Action action)
        {
            bool failed = false;
            try
            {
                action();
            }
            catch (InvalidDataException)
            {
                failed = true;
            }
            catch (ArgumentException)
            {
                failed = true;
            }
            catch (FormatException)
            {
                failed = true;
            }
            catch (IOException)
            {
                failed = true;
            }
            catch (NotSupportedException)
            {
                failed = true;
            }
            catch (UnauthorizedAccessException)
            {
                failed = true;
            }
            Assert(failed, "잘못된 입력을 거절하지 않았습니다.");
        }

        sealed class ImageIoContext : SynchronizationContext
        {
            internal int Posts;

            public override void Post(SendOrPostCallback callback, object state)
            {
                Interlocked.Increment(ref Posts);
                ThreadPool.QueueUserWorkItem(_ => callback(state));
            }
        }

        sealed class FailingWriteStream : Stream
        {
            readonly Stream target;
            int remaining;

            internal FailingWriteStream(Stream stream, int bytes)
            {
                target = stream;
                remaining = bytes;
            }

            public override bool CanRead
            {
                get { return target.CanRead; }
            }
            public override bool CanWrite
            {
                get { return true; }
            }
            public override bool CanSeek
            {
                get { return target.CanSeek; }
            }
            public override long Length
            {
                get { return target.Length; }
            }
            public override long Position
            {
                get { return target.Position; }
                set { target.Position = value; }
            }

            public override void Flush()
            {
                target.Flush();
            }

            public override int Read(byte[] bytes, int offset, int count)
            {
                return target.Read(bytes, offset, count);
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                return target.Seek(offset, origin);
            }

            public override void SetLength(long length)
            {
                target.SetLength(length);
            }

            public override void Write(byte[] bytes, int offset, int count)
            {
                if (count > remaining)
                    throw new IOException("fixture-codec-write-failure");
                target.Write(bytes, offset, count);
                remaining -= count;
            }
        }

        static Raster Asymmetric()
        {
            return new Raster(
                2,
                3,
                new byte[] { 255, 0, 0, 255, 0, 128, 0, 128, 0, 0, 64, 64, 9, 17, 31, 255, 0, 0, 0, 0, 11, 22, 33, 80 }
            );
        }

        static Element ImageElement()
        {
            return new Element
            {
                Kind = "image",
                Box = new Box(1, 0, 4, 6),
                Raster = Asymmetric(),
                Clip = new Box(2, 1, 2, 3),
            };
        }

        static Page RichPage()
        {
            Page p = new Page(new Raster(8, 7));
            p.Base.Stamp(Asymmetric(), 0, 0);
            p.Elements.Add(ImageElement());
            p.Elements.Add(
                new Element
                {
                    Kind = "text",
                    Box = new Box(-2, 2, 60, 40),
                    Text = "한글 IME 픽캔버스",
                    FontFamily = "PickCanvas Missing Fixture Font",
                    FontSize = 18,
                    TextBold = true,
                    TextItalic = true,
                    TextUnderline = true,
                    TextStrike = true,
                    Backwards = false,
                    LineWidth = 2,
                }
            );
            p.Selected = p.Elements[0].Id;
            p.Selection = new Box(0, 1, 2, 2);
            p.Extra["future"] = new Dictionary<string, object>
            {
                { "version", 2 },
                { "values", new object[] { "유지", true, null, 17 } },
            };
            p.Base.Extra["pixelOrder"] = "fixture";
            p.Elements[0].Extra["futureElement"] = 7;
            p.Elements[0].Box.Extra["anchor"] = "left";
            p.Elements[0].Ink.Extra["profile"] = "sRGB";
            p.Elements[0].Clip.Extra["cropVersion"] = 2;
            p.Elements[0].Raster.Extra["original"] = true;
            p.Selection.Extra["selectionMode"] = "pixels";
            p.Validate();
            return p;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void Make5K(string path)
        {
            Raster raster = new Raster(5120, 2880);
            raster.Stamp(Asymmetric(), 0, 0);
            raster.Stamp(Asymmetric(), 5118, 2877);
            PageStore.SaveProject(new Page(raster), path);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static Document Open5K(string path)
        {
            return new Document("5K 전용 fixture", PageStore.Load(path));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static Dictionary<string, object> Measure5K(string root)
        {
            string input = Path.Combine(root, "5k-input.pickcanvas"),
                project = Path.Combine(root, "5k-output.pickcanvas"),
                png = Path.Combine(root, "5k-output.png");
            Make5K(input);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Dictionary<string, object> result = new Dictionary<string, object>
            {
                { "width", 5120 },
                { "height", 2880 },
                { "rasterBytes", 58982400 },
                { "managedBeforeLoad", GC.GetTotalMemory(false) },
            };
            Stopwatch watch = Stopwatch.StartNew();
            try
            {
                using (Document d = Open5K(input))
                {
                    result["loadDocumentMs"] = watch.ElapsedMilliseconds;
                    watch.Restart();
                    d.Change(p =>
                    {
                        p.Base.Data[(1440 * 5120 + 2560) * 4] = 17;
                        p.Elements.Add(
                            new Element
                            {
                                Kind = "rectangle",
                                Box = new Box(20, 20, 160, 90),
                                Ink = new Ink(1, 0, 0),
                                LineWidth = 3,
                            }
                        );
                    });
                    d.Change(p =>
                    {
                        p.Base.Line(new Point(250, 200), new Point(1250, 220), new Ink(0.2, 0.1, 0.8), 12, false);
                        p.Base.Highlight(
                            new List<Point> { new Point(250, 240), new Point(950, 250), new Point(500, 240) },
                            new Ink(1, 0.6, 0),
                            32
                        );
                    });
                    Assert(d.UndoCount == 2, "5K 펜/형광펜 편집이 기존 Undo와 함께 기록되지 않았습니다.");
                    d.Undo();
                    d.Redo();
                    result["editMs"] = watch.ElapsedMilliseconds;
                    string expected = Hash(d.Page.Base.Data);
                    watch.Restart();
                    d.SaveImage(png, "PNG");
                    result["pngSaveMs"] = watch.ElapsedMilliseconds;
                    result["pngBytes"] = new FileInfo(png).Length;
                    watch.Restart();
                    d.SaveProject(project);
                    result["projectSaveMs"] = watch.ElapsedMilliseconds;
                    result["projectBytes"] = new FileInfo(project).Length;
                    watch.Restart();
                    Page loaded = PageStore.Load(project);
                    result["projectReloadMs"] = watch.ElapsedMilliseconds;
                    Assert(
                        Hash(loaded.Base.Data) == expected
                            && loaded.Elements.Count == 1
                            && loaded.Elements[0].Kind == "rectangle",
                        "5K 픽셀/독립 요소 왕복이 다릅니다."
                    );
                    result["pixelSHA256"] = expected;
                    result["logicalBytesWithDocument"] = Document.WorkspaceBytes;
                    result["managedBeforeRelease"] = GC.GetTotalMemory(false);
                }
                result["logicalBytesAfterRelease"] = Document.WorkspaceBytes;
                return result;
            }
            finally
            {
                if (File.Exists(input))
                    File.Delete(input);
                if (File.Exists(project))
                    File.Delete(project);
                if (File.Exists(png))
                    File.Delete(png);
            }
        }

        public static int Run5K(string root)
        {
            Directory.CreateDirectory(root);
            Dictionary<string, object> report;
            bool success = true;
            try
            {
                report = Measure5K(root);
            }
            catch (Exception ex)
            {
                success = false;
                report = new Dictionary<string, object> { { "error", ex.GetType().Name + ": " + ex.Message } };
            }
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Process process = Process.GetCurrentProcess();
            process.Refresh();
            report["status"] = success ? "pass" : "fail";
            report["createdUtc"] = DateTime.UtcNow.ToString("o");
            report["managedAfterGC"] = GC.GetTotalMemory(false);
            report["workingSetAfterGC"] = process.WorkingSet64;
            report["processLifetimePeakWorkingSetBytes"] = process.PeakWorkingSet64;
            report["assemblySHA256"] = Hash(File.ReadAllBytes(typeof(CoreValidation).Assembly.Location));
            report["scope"] =
                "별도 호스트 프로세스 자체 5K fixture 준비→project 읽기→픽셀/독립 사각형,펜/형광펜 편집2회→Undo/Redo→합성 PNG→project 저장→재로드→Release→강제GC; UI/coldstart/다른 구현 비교/물리RAM 상한 보장 아님";
            byte[] bytes = new UTF8Encoding(false).GetBytes(Json.Serializer().Serialize(report));
            PageStore.AtomicWrite(Path.Combine(root, "core-5k-standalone.json"), s => s.Write(bytes, 0, bytes.Length));
            return success ? 0 : 1;
        }

        public static int PerformanceRun(string root)
        {
            return Run5K(root);
        }

        public static int Run(string root)
        {
            string destination = Path.GetFullPath(root);
            Directory.CreateDirectory(destination);
            string scratch = Path.Combine(destination, "core-fixtures-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(scratch);
            Results r = new Results();
            Stopwatch total = Stopwatch.StartNew();
            Dictionary<string, object> measurements = new Dictionary<string, object>();
            r.Check(
                "mac-legacy-import-isolated-preserve-mapping-retry-conflict-cancel-links",
                delegate
                {
                    string profile = Path.Combine(scratch, "legacy-profile");
                    Directory.CreateDirectory(Path.Combine(profile, "CapturedImages"));
                    string id = Guid.NewGuid().ToString("D").ToUpperInvariant();
                    byte[] png = PngCodec.Encode(Asymmetric());
                    string source = Path.Combine(profile, "CapturedImages", id + ".png"),
                        index = Path.Combine(profile, "CapturedImages", "index.json");
                    File.WriteAllBytes(source, png);
                    void WriteIndex(string captureId) =>
                        File.WriteAllText(
                            index,
                            System.Text.Json.JsonSerializer.Serialize(
                                new[]
                                {
                                    new
                                    {
                                        id = captureId,
                                        title = "이전 제목",
                                        customTitle = "사용자 제목",
                                        date = 1.25,
                                        width = 2,
                                        height = 3,
                                        savedPath = "/fixture-do-not-open/original.png",
                                    },
                                }
                            )
                        );
                    WriteIndex(id);
                    File.WriteAllText(
                        Path.Combine(profile, "Preferences.json"),
                        "[{\"kind\":1,\"enabled\":true,\"key\":22,\"modifiers\":2816},{\"kind\":2,\"enabled\":true,\"key\":26,\"modifiers\":2816},{\"kind\":3,\"enabled\":true,\"key\":28,\"modifiers\":2816}]"
                    );
                    File.WriteAllText(
                        Path.Combine(profile, "CaptureOptions.json"),
                        "{\"copyToClipboard\":true,\"activateEditor\":true,\"autoSave\":true,\"directory\":\"/fixture-do-not-open/auto-save\"}"
                    );
                    byte[] oldIndex = File.ReadAllBytes(index);
                    Assert(MacLegacyImport.NeedsPrompt(profile), "이전 자료 안내를 찾지 못했습니다.");
                    using (CancellationTokenSource canceled = new CancellationTokenSource())
                    {
                        canceled.Cancel();
                        bool failed = false;
                        try
                        {
                            MacLegacyImport.Import(profile, canceled.Token);
                        }
                        catch (OperationCanceledException)
                        {
                            failed = true;
                        }
                        Assert(
                            failed && !File.Exists(Path.Combine(profile, "captures", "index.json")),
                            "취소가 이전 목록을 확정했습니다."
                        );
                    }
                    MacLegacyImport.Import(profile);
                    CaptureRecord imported = new CaptureLibrary(Path.Combine(profile, "captures")).Records.Single();
                    Assert(
                        imported.Id == id
                            && imported.Title == "사용자 제목"
                            && imported.CreatedUtc.StartsWith("2001-01-01T00:00:01.250", StringComparison.Ordinal)
                            && imported.SavedPath == "/fixture-do-not-open/original.png",
                        "이전 UUID/제목/날짜/외부참조 문자열이 다릅니다."
                    );
                    Assert(
                        png.SequenceEqual(File.ReadAllBytes(source))
                            && png.SequenceEqual(File.ReadAllBytes(Path.Combine(profile, "captures", id + ".png")))
                            && oldIndex.SequenceEqual(File.ReadAllBytes(index)),
                        "원본이나 PNG bytes가 변했습니다."
                    );
                    CaptureSettings settings = CaptureSettingsStore.Load(profile);
                    Assert(
                        settings.AutoCopy
                            && settings.ActivateAfterCapture
                            && settings.AutoSave
                            && settings.AutoSaveDirectory == "/fixture-do-not-open/auto-save"
                            && settings.ScreenHotkey.VirtualKey == 0x36
                            && settings.ScreenHotkey.Modifiers == 13,
                        "구 설정/Carbon 키 변환이 다릅니다."
                    );
                    Assert(!MacLegacyImport.NeedsPrompt(profile), "완료 뒤 안내를 반복합니다.");
                    File.Delete(Path.Combine(profile, "mac-legacy-import-v1.json"));
                    WriteIndex(id.ToLowerInvariant());
                    // 대소문자를 구분하는 파일시스템에서도 같은 UUID 원본 이름을 명시한다.
                    string lower = Path.Combine(profile, "CapturedImages", id.ToLowerInvariant() + ".png");
                    if (!File.Exists(lower))
                        File.WriteAllBytes(lower, png);
                    byte[] newSettings = File.ReadAllBytes(Path.Combine(profile, CaptureSettingsStore.FileName));
                    MacLegacyImport.Import(profile);
                    Assert(
                        new CaptureLibrary(Path.Combine(profile, "captures")).Records.Length == 1
                            && newSettings.SequenceEqual(
                                File.ReadAllBytes(Path.Combine(profile, CaptureSettingsStore.FileName))
                            ),
                        "재시도가 UUID를 중복 추가하거나 신규 설정을 덮었습니다."
                    );
                    File.Delete(Path.Combine(profile, "mac-legacy-import-v1.json"));
                    File.WriteAllBytes(lower, PngCodec.Encode(new Raster(2, 3)));
                    byte[] destinationIndex = File.ReadAllBytes(Path.Combine(profile, "captures", "index.json"));
                    Reject(() => MacLegacyImport.Import(profile));
                    Assert(
                        destinationIndex.SequenceEqual(
                            File.ReadAllBytes(Path.Combine(profile, "captures", "index.json"))
                        ) && !File.Exists(Path.Combine(profile, "mac-legacy-import-v1.json")),
                        "UUID 충돌이 기존 목록 또는 완료표식을 바꿨습니다."
                    );
                    byte[] broken = (byte[])png.Clone();
                    broken[29] ^= 1;
                    File.WriteAllBytes(lower, broken);
                    Reject(() => MacLegacyImport.Import(profile));
                    Assert(
                        destinationIndex.SequenceEqual(
                            File.ReadAllBytes(Path.Combine(profile, "captures", "index.json"))
                        ),
                        "PNG 손상이 기존 목록을 바꿨습니다."
                    );
                    File.WriteAllBytes(lower, png);
                    string blocker = Path.Combine(profile, "mac-legacy-import-v1.json");
                    Directory.CreateDirectory(blocker);
                    Reject(() => MacLegacyImport.Import(profile));
                    Directory.Delete(blocker);
                    MacLegacyImport.Import(profile);
                    Assert(
                        new CaptureLibrary(Path.Combine(profile, "captures")).Records.Length == 1,
                        "중단 후 재시도에서 중복이 생겼습니다."
                    );
                    string priority = Path.Combine(scratch, "legacy-priority");
                    Directory.CreateDirectory(Path.Combine(priority, "captures"));
                    Directory.CreateDirectory(Path.Combine(priority, "CapturedImages"));
                    string existingId = Guid.NewGuid().ToString("D");
                    File.WriteAllBytes(Path.Combine(priority, "captures", existingId + ".png"), png);
                    File.WriteAllText(
                        Path.Combine(priority, "captures", "index.json"),
                        System.Text.Json.JsonSerializer.Serialize(
                            new[]
                            {
                                new CaptureRecord
                                {
                                    Id = existingId,
                                    Title = "신규 우선",
                                    Width = 2,
                                    Height = 3,
                                    CreatedUtc = "2026-01-01T00:00:00Z",
                                },
                            }
                        )
                    );
                    File.WriteAllBytes(Path.Combine(priority, "CapturedImages", id + ".png"), png);
                    File.WriteAllBytes(Path.Combine(priority, "CapturedImages", "index.json"), oldIndex);
                    byte[] retainedSettings = Encoding.UTF8.GetBytes("{\"AutoCopy\":false}");
                    File.WriteAllBytes(Path.Combine(priority, CaptureSettingsStore.FileName), retainedSettings);
                    File.WriteAllText(
                        Path.Combine(priority, "Preferences.json"),
                        "손상됐지만 신규 설정이 우선하므로 읽지 않는 fixture"
                    );
                    MacLegacyImport.Import(priority);
                    CaptureRecord[] ordered = new CaptureLibrary(Path.Combine(priority, "captures")).Records;
                    Assert(
                        ordered.Length == 2
                            && ordered[0].Id == existingId
                            && ordered[1].Id == id
                            && retainedSettings.SequenceEqual(
                                File.ReadAllBytes(Path.Combine(priority, CaptureSettingsStore.FileName))
                            ),
                        "신규 우선 순서나 기존 설정 bytes를 보존하지 못했습니다."
                    );
                    string skipped = Path.Combine(scratch, "legacy-skipped");
                    Directory.CreateDirectory(skipped);
                    File.WriteAllText(Path.Combine(skipped, "Preferences.json"), "손상 fixture");
                    MacLegacyImport.Skip(skipped);
                    Assert(!MacLegacyImport.NeedsPrompt(skipped), "건너뛰기 선택을 보존하지 못했습니다.");
                    string onlyOptions = Path.Combine(scratch, "legacy-only-options");
                    Directory.CreateDirectory(onlyOptions);
                    File.WriteAllText(
                        Path.Combine(onlyOptions, "CaptureOptions.json"),
                        "{\"copyToClipboard\":false,\"activateEditor\":true,\"autoSave\":false}"
                    );
                    MacLegacyImport.Import(onlyOptions);
                    CaptureSettings defaults = CaptureSettingsStore.Load(onlyOptions);
                    Assert(
                        defaults.ActivateAfterCapture
                            && defaults.ScreenHotkey.Modifiers == 13
                            && defaults.ScreenHotkey.VirtualKey == 0x36
                            && defaults.RegionHotkey.VirtualKey == 0x38,
                        "이전 기본 활성화/단축키가 달라졌습니다."
                    );
                    string onlyCaptures = Path.Combine(scratch, "legacy-only-captures");
                    Directory.CreateDirectory(Path.Combine(onlyCaptures, "CapturedImages"));
                    File.WriteAllText(Path.Combine(onlyCaptures, "CapturedImages", "index.json"), "[]");
                    MacLegacyImport.Import(onlyCaptures);
                    Assert(
                        CaptureSettingsStore.Load(onlyCaptures).ActivateAfterCapture,
                        "CaptureOptions 부재시 구버전 true 기본값이 사라졌습니다."
                    );
                    string corrupt = Path.Combine(scratch, "legacy-corrupt");
                    Directory.CreateDirectory(corrupt);
                    File.WriteAllText(Path.Combine(corrupt, "Preferences.json"), "[]");
                    Reject(() => MacLegacyImport.Import(corrupt));
                    Assert(
                        !File.Exists(Path.Combine(corrupt, CaptureSettingsStore.FileName)),
                        "손상 설정을 신규 설정으로 확정했습니다."
                    );
                    if (!OperatingSystem.IsWindows())
                    {
                        string linked = Path.Combine(scratch, "legacy-linked");
                        Directory.CreateDirectory(linked);
                        File.CreateSymbolicLink(
                            Path.Combine(linked, "Preferences.json"),
                            Path.Combine(skipped, "Preferences.json")
                        );
                        Reject(() => MacLegacyImport.Import(linked));
                    }
                }
            );
            r.Check(
                "session-recovery-isolated-roundtrip-latest-cancel-failure-discard",
                delegate
                {
                    string profile = Path.Combine(scratch, "recovery-profile");
                    Guid id = Guid.NewGuid();
                    Page first = RichPage(),
                        latest = RichPage();
                    latest.Base.Data[0] ^= 1;
                    string path;
                    using (SessionRecovery store = new SessionRecovery(profile))
                    {
                        path = store.PathFor(id);
                        store.Write(id, first).GetAwaiter().GetResult();
                        Assert(PageStore.Load(path).Same(first), "복구 원픽셀/요소/추가필드 왕복이 다릅니다.");
                        using (SessionRecovery other = new SessionRecovery(profile))
                            Assert(!other.Pending().Contains(path), "활성 세션을 복구 대상으로 노출했습니다.");
                        store.Write(id, latest).GetAwaiter().GetResult();
                        byte[] before = File.ReadAllBytes(path);
                        using (CancellationTokenSource cancel = new CancellationTokenSource())
                        {
                            cancel.Cancel();
                            bool canceled = false;
                            try
                            {
                                store.Write(id, first, cancel.Token).GetAwaiter().GetResult();
                            }
                            catch (OperationCanceledException)
                            {
                                canceled = true;
                            }
                            Assert(
                                canceled && before.SequenceEqual(File.ReadAllBytes(path)),
                                "취소가 최신 복구본을 바꿨습니다."
                            );
                        }
                        string filler = Path.Combine(store.DirectoryPath, "limit-fixture.bin");
                        using (FileStream disk = new FileStream(filler, FileMode.CreateNew))
                        {
                            disk.SetLength(220L * 1024 * 1024);
                        }
                        Reject(() => store.Write(id, first).GetAwaiter().GetResult());
                        Assert(
                            before.SequenceEqual(File.ReadAllBytes(path)),
                            "디스크 한도 실패가 최신 복구본을 바꿨습니다."
                        );
                        File.Delete(filler);
                        Page invalid = first.Clone();
                        invalid.Selected = Guid.NewGuid();
                        Reject(() => store.Write(id, invalid).GetAwaiter().GetResult());
                        Assert(before.SequenceEqual(File.ReadAllBytes(path)), "저장 실패가 최신 복구본을 바꿨습니다.");
                        using (Document recovered = new Document("복구", PageStore.Load(path)))
                        {
                            recovered.RequiresInitialSave = true;
                            Assert(
                                recovered.Dirty && !recovered.CanUndo && !recovered.CanRedo,
                                "복구 문서 저장 상태나 Undo가 잘못됐습니다."
                            );
                        }
                        store.Discard(id);
                        Assert(!File.Exists(path), "복구본 폐기가 실패했습니다.");
                        store.Write(id, latest).GetAwaiter().GetResult();
                    }
                    using (SessionRecovery next = new SessionRecovery(profile))
                    {
                        Assert(next.Pending().Contains(path), "종료된 세션 복구본을 찾지 못했습니다.");
                        Assert(PageStore.Load(path).Same(latest), "최신 스냅샷을 보존하지 못했습니다.");
                        File.WriteAllText(path, "손상 fixture");
                        Reject(() => PageStore.Load(path));
                        Assert(File.Exists(path), "손상본을 조용히 삭제했습니다.");
                        File.Delete(path);
                    }
                }
            );
            foreach (PaintScope scope in Enum.GetValues(typeof(PaintScope)))
            foreach (bool highlight in new[] { false, true })
            {
                PaintScope mode = scope;
                bool translucent = highlight;
                r.Check(
                    "followup-R08-production-scopes-render-save-undo-" + mode + "-" + translucent,
                    delegate
                    {
                        using (Document d = new Document("그리기 회귀", new Raster(120, 100)))
                        {
                            d.Page.Elements.Add(
                                new Element
                                {
                                    Kind = "image",
                                    Box = new Box(20, 20, 80, 60),
                                    Raster = new Raster(80, 60),
                                }
                            );
                            d.Page.Selected = d.Page.Elements[0].Id;
                            Page original = d.Page.Clone();
                            Point[] path =
                            {
                                new Point(30, 50),
                                new Point(90, 50),
                                new Point(30, 50),
                                new Point(90, 50),
                            };
                            d.Change(p => p.Paint(path, new Ink(1, 0, 0), 12, translucent, mode));
                            Raster rendered = d.Page.Render();
                            int at = (50 * 120 + 60) * 4;
                            Assert(d.UndoCount == 1, "그리기 한 Undo가 아닙니다.");
                            if (mode == PaintScope.Base)
                                Assert(
                                    rendered.Data[at] == 255 && rendered.Data[at + 1] == 255,
                                    "바탕 획이 독립 이미지 위에 보입니다."
                                );
                            else
                                Assert(
                                    rendered.Data[at + 1] < (translucent ? 220 : 10),
                                    "전체/선택 획이 이미지 위에 보이지 않습니다."
                                );
                            if (mode == PaintScope.SelectedElement)
                                Assert(
                                    d.Page.Elements[0].Kind == "image"
                                        && d.Page.Elements[0].Raster.Same(original.Elements[0].Raster)
                                        && d.Page.Base.Same(original.Base),
                                    "선택 그리기가 원본 형식을 바꿨습니다."
                                );
                            if (mode == PaintScope.All)
                                Assert(
                                    d.Page.Elements.Last().Kind == "stroke"
                                        && d.Page.Elements[0].Same(original.Elements[0]),
                                    "전체 획이 독립 요소가 아닙니다."
                                );
                            string file = Path.Combine(scratch, "paint-" + mode + translucent + ".pickcanvas");
                            PageStore.SaveProject(d.Page, file);
                            Page loaded = PageStore.Load(file);
                            Assert(
                                loaded.Same(d.Page) && loaded.Render().Same(rendered),
                                "그리기 저장/표시 왕복이 다릅니다."
                            );
                            Page final = d.Page.Clone();
                            d.Undo();
                            Assert(d.Page.Same(original), "그리기 Undo 원복 실패");
                            d.Redo();
                            Assert(d.Page.Same(final), "그리기 Redo 실패");
                        }
                    }
                );
            }
            r.Check(
                "followup-R08-local-paint-erase-repaint-order-type-transform-unknown",
                delegate
                {
                    foreach (string kind in new[] { "image", "text", "rectangle", "ellipse", "line", "arrow" })
                    {
                        Page page = new Page(new Raster(120, 100));
                        Element e = new Element
                        {
                            Kind = kind,
                            Box = new Box(20, 20, 80, 60),
                            Raster = kind == "image" ? new Raster(80, 60) : null,
                            Text = kind == "text" ? "원본" : "",
                            Clip = new Box(30, 30, 60, 40),
                        };
                        page.Elements.Add(e);
                        page.Selected = e.Id;
                        Point[] path = { new Point(35, 50), new Point(85, 50) };
                        page.Paint(path, new Ink(1, 0, 0), 12, false, PaintScope.SelectedElement);
                        page.Erase(new Point(60, 40), new Point(60, 60), 16, EraserScope.SelectedElement);
                        Raster erased = page.Render();
                        int at = (50 * 120 + 60) * 4;
                        Assert(erased.Data[at + 1] > 240, "기존 획을 부분 지우지 못했습니다.");
                        page.Paint(path, new Ink(0, 0, 1), 8, false, PaintScope.SelectedElement);
                        e = page.Elements[0];
                        Raster repainted = page.Render();
                        Assert(
                            repainted.Data[at + 2] > 240 && repainted.Data[at] < 10 && e.HitTest(new Point(60, 50)),
                            "지운 뒤 추가 그리기 순서를 잃었습니다."
                        );
                        e.Paints[0].Extra["futureStroke"] = "보존";
                        e.Paints[0].Points[0].Extra["futurePoint"] = 17;
                        e.Paints[0].Ink.Extra["futureInk"] = true;
                        Page clone = page.Clone();
                        e.Box = new Box(30, 25, 80, 60);
                        e.Clip = new Box(40, 35, 60, 40);
                        Assert(e.Kind == kind && e.Paints.Count == 2, "이동이 원래 형식/획을 바꿨습니다.");
                        string file = Path.Combine(scratch, "local-" + kind + ".pickcanvas");
                        PageStore.SaveProject(page, file);
                        Page loaded = PageStore.Load(file);
                        Assert(
                            loaded.Same(page) && loaded.CompatibilityWarnings().Any(w => w.Contains("독립 획")),
                            "추가 필드 또는 구버전 경고 손실"
                        );
                        Assert(clone.Elements[0].Box.X == 20, "획 포함 clone이 독립적이지 않습니다.");
                    }
                }
            );
            r.Check(
                "followup-R08-highlighter-union-and-path-budget",
                delegate
                {
                    foreach (PaintScope mode in new[] { PaintScope.All, PaintScope.SelectedElement })
                    {
                        Page Make()
                        {
                            Page p = new Page(new Raster(100, 80));
                            Element e = new Element { Kind = "rectangle", Box = new Box(10, 10, 80, 60) };
                            p.Elements.Add(e);
                            p.Selected = e.Id;
                            return p;
                        }
                        Page once = Make(),
                            overlap = Make();
                        once.Paint(new[] { new Point(20, 40), new Point(80, 40) }, new Ink(0, 0, 0), 10, true, mode);
                        overlap.Paint(
                            new[] { new Point(20, 40), new Point(80, 40), new Point(20, 40), new Point(80, 40) },
                            new Ink(0, 0, 0),
                            10,
                            true,
                            mode
                        );
                        int at = (40 * 100 + 50) * 4;
                        Assert(
                            Math.Abs(once.Render().Data[at] - overlap.Render().Data[at]) <= 1,
                            "한 형광펜 drag 중복 농도가 다릅니다."
                        );
                        overlap.Paint(new[] { new Point(20, 40), new Point(80, 40) }, new Ink(0, 0, 0), 10, true, mode);
                        Assert(
                            overlap.Render().Data[at] < once.Render().Data[at],
                            "다음 drag 농도가 누적되지 않습니다."
                        );
                        Page before = once.Clone();
                        Reject(() =>
                            once.Paint(
                                Enumerable.Repeat(new Point(30, 30), 16385).ToArray(),
                                new Ink(),
                                10,
                                false,
                                mode
                            )
                        );
                        Assert(once.Same(before), "과도한 경로 거절이 모델을 바꿨습니다.");
                    }
                }
            );
            r.Check(
                "followup-R06-R08-live-preview-model-reference-cancel-drop",
                delegate
                {
                    EditorWindow w = new EditorWindow(Path.Combine(scratch, "core-preview-profile"), false);
                    try
                    {
                        w.PasteRaster(new Raster(160, 120, new byte[160 * 120 * 4]), true);
                        Document d = w.Active.Document;
                        Page original = d.Page.Clone();
                        Page reference = d.Page;
                        Raster raster = d.Page.Base;
                        int undo = d.UndoCount;
                        Raster Snapshot()
                        {
                            w.Canvas.Measure(new Size(w.Canvas.Width, w.Canvas.Height));
                            w.Canvas.Arrange(new Rect(0, 0, w.Canvas.Width, w.Canvas.Height));
                            return Raster.Draw((int)w.Canvas.Width, (int)w.Canvas.Height, dc => w.Canvas.Render(dc));
                        }
                        w.Canvas.FixtureBegin("move", new Point(0, 0));
                        w.Canvas.FixtureMove(new Point(-20, -10));
                        Assert(
                            Object.ReferenceEquals(reference, d.Page)
                                && Object.ReferenceEquals(raster, d.Page.Base)
                                && d.Page.Same(original)
                                && d.UndoCount == undo,
                            "크기 미리보기가 원본을 바꿨습니다."
                        );
                        Assert(
                            w.Canvas.PreviewCanvasBox.Same(new Box(-20, -10, 180, 130))
                                && w.Canvas.Width == 180 + CanvasView.Padding * 2,
                            "표시 크기 미리보기가 갱신되지 않습니다."
                        );
                        Raster preview = Snapshot();
                        int transparent =
                                ((int)CanvasView.Padding + 50) * preview.W * 4 + ((int)CanvasView.Padding + 50) * 4,
                            white = ((int)CanvasView.Padding + 60) * preview.W * 4 + ((int)CanvasView.Padding + 10) * 4;
                        Assert(
                            preview.Data[transparent] == 26 && preview.Data[white] == 255,
                            "투명 원본/흰 확장 표시가 다릅니다."
                        );
                        w.Canvas.FixtureMove(new Point(0, 0));
                        w.Canvas.FixtureEnd(new Point(0, 0));
                        Assert(
                            d.Page.Same(original) && d.UndoCount == undo && Object.ReferenceEquals(raster, d.Page.Base),
                            "원점 복귀가 변경을 남겼습니다."
                        );
                        w.Canvas.FixtureBegin("move", new Point(0, 0));
                        w.Canvas.FixtureMove(new Point(20, 10));
                        w.Canvas.Cancel();
                        Assert(
                            d.Page.Same(original) && Object.ReferenceEquals(raster, d.Page.Base) && d.UndoCount == undo,
                            "취소가 원본을 바꿨습니다."
                        );
                        w.Canvas.FixtureGesture(
                            "move",
                            new Point(0, 0),
                            new Point(-20, -10),
                            Avalonia.Input.KeyModifiers.None
                        );
                        Assert(d.Page.W == 180 && d.Page.H == 130 && d.UndoCount == undo + 1, "drop 크기/한 Undo 실패");
                        d.Undo();
                        Assert(d.Page.Same(original), "크기 Undo 실패");
                        reference = d.Page;
                        raster = d.Page.Base;
                        w.Canvas.FixtureBegin("brush", new Point(30, 30));
                        w.Canvas.FixtureMove(new Point(90, 60));
                        Assert(
                            d.Page.Same(original)
                                && Object.ReferenceEquals(reference, d.Page)
                                && Object.ReferenceEquals(raster, d.Page.Base),
                            "펜 미리보기가 모델을 바꿨습니다."
                        );
                        w.Canvas.Cancel();
                        Assert(
                            CanvasView.AnchoredPoint(new Point(0, 0), new Point(100, 100), new Point(60, 80), 2)
                                == new Point(-20, -10),
                            "포인터 기준 delta가 잘못됐습니다."
                        );
                    }
                    finally
                    {
                        w.Canvas.Cancel();
                        foreach (TabEntry entry in w.Entries)
                            entry.Document?.Release();
                        w.Entries.Clear();
                        Document.ExternalRetainedBytes = 0;
                    }
                }
            );
            r.Check(
                "followup-R06-centered-layout-actual-handle-root-anchor",
                delegate
                {
                    EditorWindow w = new EditorWindow(Path.Combine(scratch, "core-anchor-profile"), false);
                    try
                    {
                        w.PasteRaster(new Raster(160, 120), true);
                        w.Canvas.Zoom = 1;
                        w.Canvas.Refresh(false);
                        w.Show();
                        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                        void Layout()
                        {
                            Avalonia.Controls.Control content = (Avalonia.Controls.Control)w.Content;
                            content.Measure(new Size(1280, 800));
                            content.Arrange(new Rect(0, 0, 1280, 800));
                            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                        }
                        Point Root(Point p)
                        {
                            return w
                                .Canvas.TranslatePoint(new Point(CanvasView.Padding + p.X, CanvasView.Padding + p.Y), w)
                                .Value;
                        }
                        Layout();
                        foreach (
                            Point corner in new[]
                            {
                                new Point(0, 0),
                                new Point(160, 0),
                                new Point(0, 120),
                                new Point(160, 120),
                            }
                        )
                        {
                            Vector delta = new Vector(corner.X == 0 ? -20 : 20, corner.Y == 0 ? -10 : 10);
                            Point origin = Root(corner);
                            Page before = w.Active.Document.Page.Clone();
                            Avalonia.Media.ITransform transform = w.Canvas.RenderTransform;
                            w.Canvas.FixtureBegin("move", corner);
                            w.Canvas.FixtureMove(corner + delta);
                            Layout();
                            Box preview = w.Canvas.PreviewCanvasBox;
                            Point actual = Root(
                                    new Point(corner.X == 0 ? 0 : preview.W, corner.Y == 0 ? 0 : preview.H)
                                ),
                                expected = origin + delta;
                            Assert(
                                Math.Abs(actual.X - expected.X) < .01 && Math.Abs(actual.Y - expected.Y) < .01,
                                "가운데 배치가 실제 손잡이와 포인터 기준을 분리했습니다: " + actual + " / " + expected
                            );
                            Assert(w.Active.Document.Page.Same(before), "위치 보정이 원본 문서를 바꿨습니다.");
                            w.Canvas.Cancel();
                            Layout();
                            Assert(
                                Object.ReferenceEquals(transform, w.Canvas.RenderTransform),
                                "취소 후 원래 화면 변환을 복원하지 않았습니다."
                            );
                        }
                    }
                    finally
                    {
                        w.Canvas.Cancel();
                        foreach (TabEntry entry in w.Entries)
                            entry.Document?.Release();
                        w.Entries.Clear();
                        Document.ExternalRetainedBytes = 0;
                        w.Close();
                    }
                }
            );
            r.Check(
                "followup-R09-production-completion-after-cleanup-and-continuous-brush",
                delegate
                {
                    EditorWindow w = new EditorWindow(Path.Combine(scratch, "core-completion-profile"), false);
                    try
                    {
                        int completed = 0;
                        Action<Element> callback = w.Canvas.CompleteElementCreation;
                        w.Canvas.CompleteElementCreation = element =>
                        {
                            Assert(
                                !w.Canvas.HasGesture && w.Active.Document.Page.Selected == null,
                                "생성 콜백 전에 gesture 정리가 끝나지 않았거나 새 도형이 선택되었습니다."
                            );
                            callback?.Invoke(element);
                            completed++;
                        };
                        foreach (string kind in new[] { "line", "arrow", "rectangle", "ellipse" })
                        {
                            w.PasteRaster(new Raster(160, 120), true);
                            Document d = w.Active.Document;
                            w.Canvas.FixtureGesture(
                                kind,
                                new Point(25, 25),
                                new Point(100, 85),
                                Avalonia.Input.KeyModifiers.None
                            );
                            Assert(
                                w.Canvas.Tool == kind && d.Page.Elements.Single().Kind == kind && d.UndoCount == 1,
                                "유효 도형 생성/도구 유지/한 Undo 실패"
                            );
                            d.Undo();
                            Page before = d.Page.Clone();
                            w.Canvas.FixtureGesture(
                                kind,
                                new[] { new Point(25, 25), new Point(100, 85), new Point(25, 25) },
                                Avalonia.Input.KeyModifiers.None
                            );
                            Assert(d.Page.Same(before) && d.UndoCount == 0, "도형 원점 복귀가 생성/Undo를 남겼습니다.");
                        }
                        Assert(completed == 4, "무효 도형이 완료 콜백을 호출했습니다.");
                        foreach (string tool in new[] { "brush", "highlighter" })
                        {
                            w.Canvas.FixtureGesture(
                                tool,
                                new Point(25, 25),
                                new Point(100, 85),
                                Avalonia.Input.KeyModifiers.None
                            );
                            Assert(w.Canvas.Tool == tool && completed == 4, "펜이 연속 도구를 유지하지 못했습니다.");
                        }
                    }
                    finally
                    {
                        w.Canvas.Cancel();
                        foreach (TabEntry entry in w.Entries)
                            entry.Document?.Release();
                        w.Entries.Clear();
                        Document.ExternalRetainedBytes = 0;
                    }
                }
            );
            r.Check(
                "followup-R08-selection-empty-and-invalid-stroke-boundary",
                delegate
                {
                    using (Document d = new Document("빈 선택", new Raster(120, 100)))
                    {
                        Page original = d.Page.Clone();
                        d.Change(p =>
                            p.Paint(
                                new[] { new Point(20, 20), new Point(80, 40) },
                                new Ink(),
                                8,
                                false,
                                PaintScope.SelectedElement
                            )
                        );
                        Assert(
                            d.Page.Same(original) && d.UndoCount == 0,
                            "선택 없는 선택 요소 그리기가 바탕을 바꿨습니다."
                        );
                        d.Page.Paint(
                            new[] { new Point(20, 20), new Point(80, 40) },
                            new Ink(),
                            8,
                            false,
                            PaintScope.All
                        );
                        Element e = d.Page.Elements.Single();
                        e.Paints[0].ErasureOffset = 1;
                        Reject(d.Page.Validate);
                        e.Paints[0].ErasureOffset = 0;
                        e.Paints[0].Points[0].X = Double.NaN;
                        Reject(d.Page.Validate);
                        e.Paints[0].Points[0].X = 0;
                        e.Paints[0].RX = 0;
                        Reject(d.Page.Validate);
                    }
                }
            );
            r.Check(
                "followup-R08-independent-stroke-style-undo",
                delegate
                {
                    using (Document d = new Document("획 속성", new Raster(120, 100)))
                    {
                        d.Page.Paint(
                            new[] { new Point(20, 50), new Point(100, 50) },
                            new Ink(1, 0, 0),
                            8,
                            false,
                            PaintScope.All
                        );
                        Page original = d.Page.Clone();
                        d.Change(p =>
                        {
                            Element stroke = p.Elements.Single();
                            stroke.SetStrokeInk(new Ink(0, 0, 1));
                            stroke.SetStrokeWidth(16);
                        });
                        Element e = d.Page.Elements.Single();
                        Assert(
                            e.Ink.B == 1
                                && e.Paints[0].Ink.B == 1
                                && e.LineWidth == 16
                                && e.Paints[0].RX == original.Elements[0].Paints[0].RX * 2,
                            "독립 획 속성이 실제 경로에 반영되지 않습니다."
                        );
                        Page edited = d.Page.Clone();
                        int undo = d.UndoCount;
                        d.Change(p =>
                        {
                            p.Elements[0].SetStrokeWidth(16);
                            p.Elements[0].SetStrokeInk(new Ink(0, 0, 1));
                        });
                        Assert(d.UndoCount == undo && d.Page.Same(edited), "같은 획 속성이 Undo를 추가합니다.");
                        d.Undo();
                        Assert(d.Page.Same(original), "획 속성 Undo가 다릅니다.");
                    }
                }
            );
            r.Check(
                "followup-R08-wide-independent-stroke-visible-clip-crop-transform-save-undo",
                delegate
                {
                    foreach (bool highlight in new[] { false, true })
                        using (Document d = new Document("넓은 획", new Raster(360, 260)))
                        {
                            d.Page.Paint(
                                new[] { new Point(80, 100), new Point(180, 100) },
                                new Ink(1, 0, 0),
                                8,
                                highlight,
                                PaintScope.All
                            );
                            Assert(d.Page.Selected == null, "새 획이 자동 선택되었습니다.");
                            d.Page.Selected = d.Page.Elements.Single().Id;
                            Page original = d.Page.Clone();
                            d.Change(p => p.Elements.Single().SetStrokeWidth(80));
                            Page wide = d.Page.Clone();
                            Raster visible = d.Page.Render();
                            int at = (70 * 360 + 130) * 4;
                            Assert(
                                visible.Data[at + 1] < (highlight ? 220 : 10)
                                    && d.Page.Elements[0].HitTest(new Point(130, 70)),
                                "두께 확대가 원래 Box 밖에서 잘렸습니다."
                            );
                            Page cropped = wide.Clone();
                            cropped.Resize(new Box(100, 60, 60, 20));
                            Raster crop = cropped.Render();
                            Assert(
                                cropped.Elements.Count == 1
                                    && crop.Data[(10 * 60 + 30) * 4 + 1] < (highlight ? 220 : 10),
                                "확대 외곽만 남긴 캔버스 자르기가 획을 버렸습니다."
                            );
                            Page clipped = wide.Clone();
                            clipped.Elements[0].Clip = new Box(90, 90, 80, 20);
                            Assert(
                                !clipped.Elements[0].HitTest(new Point(130, 70))
                                    && clipped.Render().Data[at + 1] == 255,
                                "명시적인 crop Clip을 무시했습니다."
                            );
                            d.Change(p =>
                                p.Paint(
                                    new[] { new Point(120, 70), new Point(140, 70) },
                                    new Ink(0, 0, 1),
                                    8,
                                    false,
                                    PaintScope.SelectedElement
                                )
                            );
                            Page local = d.Page.Clone();
                            Assert(d.Page.Render().Same(visible), "추가 local 획이 원래 Box 밖으로 나왔습니다.");
                            d.Change(p =>
                                p.Erase(new Point(130, 70), new Point(130, 70), 12, EraserScope.SelectedElement)
                            );
                            Page erased = d.Page.Clone();
                            Assert(d.Page.Render().Data[at + 1] == 255, "확대 외곽을 부분 지우지 못했습니다.");
                            d.Change(p =>
                            {
                                Element e = p.Elements[0];
                                e.Box.X += 10;
                                e.Box.Y += 10;
                                e.Box.W *= 2;
                                e.Box.H *= 2;
                            });
                            Raster transformed = d.Page.Render();
                            Assert(
                                transformed.Data[(58 * 360 + 198) * 4 + 1] == 255
                                    && transformed.Data[(58 * 360 + 228) * 4 + 1] < (highlight ? 220 : 10),
                                "확대 획 이동/resize에서 부분 지움 위치가 달라졌습니다."
                            );
                            string file = Path.Combine(scratch, "wide-stroke-" + highlight + ".pickcanvas");
                            PageStore.SaveProject(d.Page, file);
                            Page loaded = PageStore.Load(file);
                            Assert(
                                loaded.Same(d.Page) && loaded.Render().Same(transformed),
                                "넓은 획 저장 왕복이 다릅니다."
                            );
                            d.Undo();
                            Assert(d.Page.Same(erased), "이동/resize Undo 실패");
                            d.Undo();
                            Assert(d.Page.Same(local), "넓은 획 지우개 Undo 실패");
                            d.Undo();
                            Assert(d.Page.Same(wide), "local 획 Undo 실패");
                            d.Undo();
                            Assert(d.Page.Same(original), "두께 확대 Undo 실패");
                        }
                }
            );
            r.Check(
                "followup-R08-local-line-endpoint-repeated-cross-restores-path",
                delegate
                {
                    EditorWindow w = new EditorWindow(Path.Combine(scratch, "core-painted-endpoints"), false);
                    try
                    {
                        foreach (string kind in new[] { "line", "arrow" })
                        {
                            w.PasteRaster(new Raster(280, 230), true);
                            Document d = w.Active.Document;
                            Element line = new Element { Kind = kind };
                            line.SetLineEndpoints(new Point(50, 50), new Point(150, 130));
                            d.Page.Elements.Add(line);
                            d.Page.Selected = line.Id;
                            d.Page.Paint(
                                new[] { new Point(70, 70), new Point(100, 90) },
                                new Ink(1, 0, 0),
                                8,
                                false,
                                PaintScope.SelectedElement
                            );
                            Page original = d.Page.Clone();
                            w.Canvas.FixtureGesture(
                                "move",
                                new[] { new Point(50, 50), new Point(180, 150), new Point(200, 170) },
                                Avalonia.Input.KeyModifiers.Control
                            );
                            Element expected = original.Elements[0].Clone();
                            expected.SetLineEndpoints(new Point(200, 170), new Point(150, 130));
                            Assert(
                                d.Page.Elements[0].Same(expected) && d.UndoCount == 1,
                                "끝점 다중 교차가 local 경로를 이중 반전했습니다."
                            );
                            d.Undo();
                            Assert(d.Page.Same(original), "끝점 다중 교차 Undo 실패");
                        }
                    }
                    finally
                    {
                        w.Canvas.Cancel();
                        foreach (TabEntry entry in w.Entries)
                            entry.Document?.Release();
                        w.Entries.Clear();
                        Document.ExternalRetainedBytes = 0;
                    }
                }
            );
            r.Check(
                "feedback-F17-native-insert-independent-axes-one-undo",
                delegate
                {
                    foreach (
                        PixelSize size in new[]
                        {
                            new PixelSize(130, 30),
                            new PixelSize(40, 140),
                            new PixelSize(130, 140),
                            new PixelSize(30, 20),
                        }
                    )
                        using (Document d = new Document("삽입 회귀", new Raster(100, 80)))
                        {
                            d.Page.Base.Stamp(Asymmetric(), 5, 6);
                            Page original = d.Page.Clone();
                            Raster image = new Raster(size.Width, size.Height);
                            image.Stamp(Asymmetric(), 0, 0);
                            d.InsertImage(image);
                            Element inserted = d.Page.Elements.Single();
                            Assert(
                                d.Page.W == Math.Max(100, image.W)
                                    && d.Page.H == Math.Max(80, image.H)
                                    && inserted.Box.X == 0
                                    && inserted.Box.Y == 0
                                    && inserted.Box.W == image.W
                                    && inserted.Box.H == image.H
                                    && inserted.Raster.Same(image),
                                "확장 또는 원본 1:1 삽입이 다릅니다."
                            );
                            Assert(
                                d.Page.Base.Crop(new Box(0, 0, 100, 80)).Same(original.Base)
                                    && d.UndoCount == 1
                                    && d.Page.Selected == inserted.Id,
                                "기존 좌표/픽셀/선택 또는 한 Undo가 다릅니다."
                            );
                            Page final = d.Page.Clone();
                            d.Undo();
                            Assert(d.Page.Same(original), "삽입+확장이 한 Undo로 복원되지 않았습니다.");
                            d.Redo();
                            Assert(d.Page.Same(final), "삽입 Redo가 다릅니다.");
                        }
                }
            );
            r.Check(
                "feedback-F17-budget-rejection-preserves-page-undo-redo",
                delegate
                {
                    using (Document d = new Document("원자 거절", new Raster(20, 20)))
                    {
                        d.Change(p => p.Base.Data[0] = 10);
                        d.Change(p => p.Base.Data[1] = 20);
                        d.Undo();
                        Page old = d.Page.Clone();
                        int undo = d.UndoCount,
                            redo = d.RedoCount;
                        long retained = Document.ExternalRetainedBytes;
                        try
                        {
                            Document.ExternalRetainedBytes =
                                ImageLimits.MaxWorkspaceBytes - (Document.WorkspaceBytes - retained) - 8;
                            Reject(() => d.InsertImage(Asymmetric()));
                        }
                        finally
                        {
                            Document.ExternalRetainedBytes = retained;
                        }
                        Assert(
                            d.Page.Same(old) && d.UndoCount == undo && d.RedoCount == redo,
                            "삽입 거절이 페이지 또는 Undo/Redo를 바꿨습니다."
                        );
                        d.EditingLocked = true;
                        d.InsertImage(Asymmetric());
                        Assert(d.Page.Same(old) && d.UndoCount == undo, "잠긴 문서가 삽입됐습니다.");
                    }
                }
            );
            r.Check(
                "feedback-F09-endpoints-directions-degenerate-save-roundtrip",
                delegate
                {
                    Point center = new Point(55, 55);
                    foreach (
                        Point end in new[]
                        {
                            new Point(15, 15),
                            new Point(95, 15),
                            new Point(15, 95),
                            new Point(95, 95),
                            new Point(55, 15),
                            new Point(55, 95),
                            new Point(15, 55),
                            new Point(95, 55),
                            center,
                        }
                    )
                    {
                        Element line = new Element
                        {
                            Kind = "arrow",
                            Box = new Box(0, 0, 1, 1),
                            LineWidth = 3,
                        };
                        line.Box.Extra["anchor"] = "유지";
                        line.SetLineEndpoints(center, end);
                        Point[] ends = line.LineEndpoints();
                        Assert(
                            ends[0] == center && ends[1] == end && line.Box.Extra.ContainsKey("anchor"),
                            "끝점 또는 방향/추가 필드가 다릅니다."
                        );
                        Page page = new Page(new Raster(110, 110));
                        page.Elements.Add(line);
                        string path = Path.Combine(scratch, "endpoints.pickcanvas");
                        PageStore.SaveProject(page, path);
                        Assert(page.Same(PageStore.Load(path)), "선 끝점 저장 왕복이 다릅니다.");
                        Raster render = page.Render();
                        Assert(render.Data.Where((v, i) => i % 4 == 0).Any(v => v < 200), "화살표 렌더가 비었습니다.");
                    }
                }
            );
            r.Check(
                "feedback-F14-alpha-default-clone-project-and-production-rgba",
                delegate
                {
                    Ink half = new Ink(1, 0, 0) { A = .5 };
                    half.Extra["profile"] = "유지";
                    Raster pixels = new Raster(20, 20);
                    pixels.Line(new Point(4, 10), new Point(16, 10), half, 6, false);
                    int offset = (10 * 20 + 10) * 4;
                    Assert(
                        pixels.Data[offset] == 255
                            && Math.Abs(pixels.Data[offset + 1] - 128) <= 1
                            && pixels.Data[offset + 3] == 255
                            && half.Clone().Same(half),
                        "펜의 실제 RGBA 투명도 또는 clone이 다릅니다."
                    );
                    Raster transparent = new Raster(20, 20, new byte[20 * 20 * 4]);
                    transparent.Line(new Point(4, 10), new Point(16, 10), half, 6, false);
                    Assert(
                        Math.Abs(transparent.Data[offset] - 128) <= 1
                            && transparent.Data[offset + 1] == 0
                            && Math.Abs(transparent.Data[offset + 3] - 128) <= 1,
                        "투명 바탕의 premultiplied RGBA가 다릅니다."
                    );
                    Page p = new Page(pixels);
                    p.Elements.Add(
                        new Element
                        {
                            Kind = "rectangle",
                            Box = new Box(2, 2, 16, 16),
                            Ink = half,
                        }
                    );
                    string path = Path.Combine(scratch, "alpha.pickcanvas");
                    PageStore.SaveProject(p, path);
                    Assert(
                        p.Same(PageStore.Load(path)) && File.ReadAllText(path).Contains("\"a\":0.5"),
                        "알파/추가 필드 저장이 다릅니다."
                    );
                    p.Elements[0].Ink.A = 1;
                    PageStore.SaveProject(p, path);
                    Assert(!File.ReadAllText(path).Contains("\"a\":"), "기본 불투명 알파가 기존 형식에 추가됐습니다.");
                }
            );
            r.Check(
                "feedback-F07-text-background-render-save-undo-transparent",
                delegate
                {
                    Page p = new Page(new Raster(80, 60));
                    Element text = new Element
                    {
                        Kind = "text",
                        Text = "",
                        Box = new Box(10, 10, 50, 30),
                    };
                    p.Elements.Add(text);
                    using (Document d = new Document("텍스트 배경", p))
                    {
                        d.Change(page => page.Elements[0].TextBackground = new Ink(1, 0, 0) { A = .5 });
                        Raster rendered = d.Page.Render();
                        int offset = (20 * 80 + 20) * 4;
                        Assert(
                            rendered.Data[offset] == 255
                                && Math.Abs(rendered.Data[offset + 1] - 128) <= 1
                                && rendered.Data[offset + 3] == 255,
                            "텍스트 배경 알파 렌더가 다릅니다."
                        );
                        string path = Path.Combine(scratch, "text-background.pickcanvas");
                        PageStore.SaveProject(d.Page, path);
                        Assert(d.Page.Same(PageStore.Load(path)), "텍스트 배경 저장이 다릅니다.");
                        d.Undo();
                        Assert(
                            d.Page.Elements[0].TextBackground == null && d.Page.Render().Data.All(v => v == 255),
                            "배경 투명 Undo가 다릅니다."
                        );
                        d.Redo();
                        Assert(d.Page.Elements[0].TextBackground.A == .5, "배경 Redo가 다릅니다.");
                    }
                }
            );
            r.Check(
                "feedback-F18-scopes-partial-render-no-flatten-save-undo",
                delegate
                {
                    foreach (EraserScope scope in Enum.GetValues(typeof(EraserScope)))
                    {
                        Page p = new Page(new Raster(100, 100));
                        p.Base.Line(new Point(5, 10), new Point(95, 10), new Ink(0, 0, 1), 10, false);
                        Raster red = new Raster(60, 60);
                        red.Line(new Point(0, 30), new Point(60, 30), new Ink(1, 0, 0), 128, false);
                        Element element = new Element
                        {
                            Kind = "image",
                            Box = new Box(20, 20, 60, 60),
                            Raster = red,
                            Clip = new Box(20, 20, 60, 60),
                        };
                        p.Elements.Add(element);
                        p.Selected = element.Id;
                        using (Document d = new Document("지우개 범위", p))
                        {
                            d.Change(page =>
                            {
                                page.Erase(new Point(50, 5), new Point(50, 85), 12, scope);
                                page.Erase(new Point(50, 85), new Point(50, 5), 12, scope);
                            });
                            Raster render = d.Page.Render();
                            int hole = (50 * 100 + 50) * 4,
                                outside = (50 * 100 + 30) * 4,
                                basePixel = (10 * 100 + 50) * 4;
                            Assert(
                                render.Data[hole + 1] == (scope == EraserScope.Base ? 0 : 255)
                                    && render.Data[outside + 1] == 0,
                                "지우개의 부분 구멍/외부 영역 또는 겹친 마스크 렌더가 다릅니다."
                            );
                            Assert(
                                d.Page.Base.Data[basePixel] == (scope == EraserScope.SelectedElement ? 0 : 255),
                                "바탕 지우개 범위가 다릅니다."
                            );
                            Assert(
                                d.Page.Elements.Single().Kind == "image" && d.Page.Elements[0].Raster.Same(red),
                                "요소 원본이 평탄화되거나 변했습니다."
                            );
                            string path = Path.Combine(scratch, "erase.pickcanvas");
                            PageStore.SaveProject(d.Page, path);
                            Page loaded = PageStore.Load(path);
                            Assert(
                                d.Page.Same(loaded) && loaded.Render().Same(render),
                                "지우개 저장 왕복에서 원본이 다시 나타났습니다."
                            );
                            d.Undo();
                            Assert(d.Page.Same(p), "지우개 한 Undo가 다릅니다.");
                        }
                    }
                }
            );
            r.Check(
                "mac-F18-erasure-exact-element-and-document-limits-atomic-undo-file",
                delegate
                {
                    foreach (bool wholeDocument in new[] { false, true })
                    {
                        Page page = new Page(new Raster(40, 40));
                        int[] counts = wholeDocument
                            ? new[] { 4096, 4096, 4096, 4096, 4096, 4096, 4096, 4095, 0 }
                            : new[] { 4095 };
                        foreach (int count in counts)
                        {
                            Element element = new Element { Kind = "rectangle", Box = new Box(5, 5, 30, 30) };
                            for (int i = 0; i < count; i++)
                                element.Erasures.Add(
                                    new Erasure
                                    {
                                        AX = .4,
                                        AY = .4,
                                        BX = .5,
                                        BY = .5,
                                        RX = .1,
                                        RY = .1,
                                    }
                                );
                            page.Elements.Add(element);
                        }
                        page.Selected = page.Elements.Last().Id;
                        using (Document doc = new Document("지우개 한도 자체 검증", page))
                        {
                            Page before = doc.Page.Clone();
                            int undo = doc.UndoCount;
                            doc.Change(p =>
                                p.Erase(new Point(18, 18), new Point(19, 19), 2, EraserScope.SelectedElement)
                            );
                            Page atLimit = doc.Page.Clone();
                            Assert(
                                doc.UndoCount == undo + 1
                                    && doc.Page.Elements.Sum(e => e.Erasures.Count) == (wholeDocument ? 32768 : 4096),
                                "정확한 지우개 한도 허용 실패"
                            );
                            Reject(() =>
                                doc.Change(p =>
                                    p.Erase(new Point(18, 18), new Point(19, 19), 2, EraserScope.SelectedElement)
                                )
                            );
                            Assert(
                                doc.Page.Same(atLimit) && doc.UndoCount == undo + 1 && doc.RedoCount == 0,
                                "한도 초과가 문서/이력을 변경했습니다."
                            );
                            string path = Path.Combine(
                                scratch,
                                wholeDocument ? "erase-document-limit.pickcanvas" : "erase-element-limit.pickcanvas"
                            );
                            PageStore.SaveProject(doc.Page, path);
                            Assert(PageStore.Load(path).Same(atLimit), "정확한 지우개 한도 파일 왕복 실패");
                            doc.Undo();
                            Assert(doc.Page.Same(before), "정확한 한도 Undo 복원 실패");
                            doc.Redo();
                            Assert(doc.Page.Same(atLimit), "정확한 한도 Redo 복원 실패");
                        }
                    }
                }
            );
            r.Check(
                "feedback-F18-mask-move-resize-clip-extras-and-selected-none",
                delegate
                {
                    Page page = new Page(new Raster(100, 100));
                    Element e = new Element
                    {
                        Kind = "rectangle",
                        Box = new Box(20, 20, 40, 40),
                        Clip = new Box(20, 20, 40, 40),
                        LineWidth = 6,
                        Ink = new Ink(1, 0, 0),
                    };
                    page.Elements.Add(e);
                    Page unchanged = page.Clone();
                    page.Erase(new Point(20, 20), new Point(60, 20), 12, EraserScope.SelectedElement);
                    Assert(page.Same(unchanged), "선택 없는 지우개가 문서를 바꿨습니다.");
                    page.Selected = e.Id;
                    page.Erase(new Point(20, 5), new Point(60, 5), 4, EraserScope.SelectedElement);
                    Assert(e.Erasures.Count == 0, "clip 밖 지우개가 요소를 바꿨습니다.");
                    page.Erase(new Point(20, 40), new Point(20, 40), 14, EraserScope.SelectedElement);
                    e.Erasures[0].Extra["futureMask"] = new object[] { "보존", 7 };
                    e.Box = new Box(30, 20, 60, 60);
                    e.Clip = new Box(30, 20, 60, 60);
                    Raster rendered = page.Render();
                    Assert(
                        rendered.Data[(50 * 100 + 31) * 4 + 1] == 255 && rendered.Data[(30 * 100 + 31) * 4 + 1] < 100,
                        "요소 이동/크기 변경의 마스크가 다릅니다."
                    );
                    string path = Path.Combine(scratch, "mask-extras.pickcanvas");
                    PageStore.SaveProject(page, path);
                    Page loaded = PageStore.Load(path);
                    Assert(
                        loaded.Same(page)
                            && loaded.Render().Same(rendered)
                            && loaded.CompatibilityWarnings().Any(w => w.Contains("Mac")),
                        "마스크 추가필드/렌더/호환 경고가 다릅니다."
                    );
                    Element line = new Element { Kind = "line" };
                    line.SetLineEndpoints(new Point(10, 30), new Point(70, 30));
                    line.Erase(new Point(25, 30), new Point(25, 30), 8);
                    line.SetLineEndpoints(new Point(70, 30), new Point(10, 30));
                    Assert(
                        Math.Abs(line.Erasures[0].AX - .75) < 1e-9,
                        "선 끝점 교차가 마스크 방향을 바꾸지 않았습니다."
                    );
                }
            );
            r.Check(
                "feedback-F16-transparent-overlap-cut-move-stamp-export",
                delegate
                {
                    Raster basePixels = new Raster(12, 12);
                    basePixels.Line(new Point(0, 7), new Point(12, 7), new Ink(0, 0, 1), 8, false);
                    basePixels.Stamp(Asymmetric(), 2, 2);
                    Page original = new Page(basePixels);
                    original.Selection = new Box(2, 2, 2, 3);
                    original.Elements.Add(new Element { Kind = "rectangle", Box = new Box(8, 8, 2, 2) });
                    using (Document d = new Document("반투명 선택 이동", original))
                    {
                        d.Change(p => p.MovePixels(p.Selection, 3, 3));
                        Assert(
                            d.Page.Base.Crop(new Box(3, 3, 2, 3)).Data.SequenceEqual(Asymmetric().Data)
                                && d.Page.Base.Crop(new Box(2, 2, 2, 1)).Data.All(v => v == 255),
                            "겹친 이동의 원본 RGBA/흰 원점이 다릅니다."
                        );
                        Assert(
                            d.Page.Elements[0].Same(original.Elements[0]) && d.UndoCount == 1,
                            "바탕 픽셀 이동이 독립 요소를 바꾸거나 이력을 중복했습니다."
                        );
                        string path = Path.Combine(scratch, "transparent-moved.png");
                        PageStore.SaveImage(d.Page, path, "PNG");
                        Raster loaded = PageStore.LoadImage(path);
                        Assert(
                            loaded.Data.SequenceEqual(d.Page.Render().Data),
                            "이동과 PNG 합성 재열기 RGBA가 다릅니다."
                        );
                        d.Undo();
                        Assert(d.Page.Same(original), "반투명 선택 이동 Undo가 다릅니다.");
                    }
                }
            );
            r.Check(
                "asymmetric-project-rgba-alpha-uuid-clip-selection-unknown-roundtrip",
                delegate
                {
                    Page original = RichPage();
                    string path = Path.Combine(scratch, "asymmetric.pickcanvas");
                    PageStore.SaveProject(original, path);
                    Page loaded = PageStore.Load(path);
                    Assert(original.Same(loaded), "픽셀/요소/선택/추가 필드 왕복이 다릅니다.");
                    Assert(loaded.CompatibilityWarnings().Count >= 2, "추가 필드 또는 없는 글꼴 경고가 없습니다.");
                    string text = File.ReadAllText(path);
                    Assert(
                        text.Contains("\"base\"") && text.Contains("\"data\"") && !text.Contains("\"past\""),
                        "Mac 키 구조 또는 Undo 제외 계약이 다릅니다."
                    );
                    PageStore.SaveProject(loaded, path);
                    Assert(loaded.Same(PageStore.Load(path)), "두 번째 원자 교체 저장이 다릅니다.");
                }
            );
            r.Check(
                "legacy-mac-json-load-save-reload",
                delegate
                {
                    // v1 Mac의 Codable 키와 Base64 RGBA를 직접 고정해 현재 writer와 독립적으로 검사한다.
                    string input = Path.Combine(scratch, "legacy-mac.pickcanvas");
                    File.WriteAllText(
                        input,
                        """{"base":{"w":2,"h":2,"data":"/////wkRH/8LFiFQAAAAAA=="},"elements":[{"id":"25272499-2439-4BB5-AB6A-CB5ADF313EDA","kind":"text","box":{"x":0,"y":0,"w":2,"h":2},"text":"이전 형식","ink":{"r":0.12,"g":0.16,"b":0.24},"reverse":false,"backwards":false}],"selected":"25272499-2439-4BB5-AB6A-CB5ADF313EDA"}"""
                    );
                    Page original = PageStore.Load(input);
                    string path = Path.Combine(scratch, "legacy-roundtrip.pickcanvas");
                    PageStore.SaveProject(original, path);
                    Page loaded = PageStore.Load(path);
                    Assert(
                        original.Same(loaded) && loaded.W == 2 && loaded.H == 2 && loaded.Elements.Count == 1,
                        "이전 Mac 형식 왕복이 다릅니다."
                    );
                    Assert(
                        loaded.Base.Data.SequenceEqual(
                            new byte[] { 255, 255, 255, 255, 9, 17, 31, 255, 11, 22, 33, 80, 0, 0, 0, 0 }
                        ),
                        "이전 Base64 RGBA가 다릅니다."
                    );
                }
            );
            r.Check(
                "avalonia-premultiplied-rgba-conversion-asymmetric-exact",
                delegate
                {
                    Raster a = Asymmetric();
                    using (Avalonia.Media.Imaging.Bitmap bitmap = a.ToBitmapSource())
                        Assert(a.Same(Raster.FromBitmapSource(bitmap)), "Avalonia 변환이 채널/알파/행을 변경했습니다.");
                    Raster odd = a.Crop(new Box(-1, -1, 5, 7));
                    using (Avalonia.Media.Imaging.Bitmap bitmap = odd.ToBitmapSource())
                        Assert(odd.Same(Raster.FromBitmapSource(bitmap)), "홀수 너비 변환이 행 간격을 변경했습니다.");
                }
            );
            r.Check(
                "crop-no-resample-offset-and-white-expand",
                delegate
                {
                    Raster a = Asymmetric();
                    Raster crop = a.Crop(new Box(1, 1, 1, 2));
                    Assert(
                        crop.Data.SequenceEqual(new byte[] { 9, 17, 31, 255, 11, 22, 33, 80 }),
                        "원래 크기 잘라내기가 다릅니다."
                    );
                    Raster expanded = a.Crop(new Box(-1, -1, 4, 5));
                    Assert(expanded.W == 4 && expanded.H == 5, "확장 크기가 다릅니다.");
                    Assert(expanded.Data.Take(16).All(b => b == 255), "확장 바깥이 흰색이 아닙니다.");
                    Assert(
                        expanded.Crop(new Box(1, 1, 2, 3)).Data.SequenceEqual(a.Data),
                        "확장에서 원래 픽셀이 변했습니다."
                    );
                }
            );
            r.Check(
                "resize-crop-undo-restores-hidden-pixels-elements-selection",
                delegate
                {
                    Page original = RichPage();
                    Document d = new Document("crop", original);
                    d.Change(p => p.Resize(new Box(1, 1, 3, 3)));
                    Assert(
                        d.Page.W == 3
                            && d.Page.H == 3
                            && !d.Page.Selected.HasValue
                            && d.Page.Selection == null
                            && d.CanUndo,
                        "resize 결과가 올바르지 않습니다."
                    );
                    Assert(
                        d.Page.Elements[0].Raster.Data.SequenceEqual(original.Elements[0].Raster.Data),
                        "이미지 요소 원본이 손실됐습니다."
                    );
                    Box expectedClip = original.Elements[0].Clip.Clone();
                    expectedClip.X = 1;
                    expectedClip.Y = 0;
                    Assert(
                        d.Page.Elements[0].Box.X == 0
                            && d.Page.Elements[0].Box.Y == -1
                            && d.Page.Elements[0].Clip.Same(expectedClip),
                        "요소 위치 또는 clip/추가 필드가 다릅니다."
                    );
                    d.Undo();
                    Assert(d.Page.Same(original), "Undo가 잘린 픽셀/요소/선택을 복구하지 않았습니다.");
                    d.Redo();
                    Assert(d.Page.W == 3, "Redo가 다릅니다.");
                }
            );
            r.Check(
                "resize-whiteexpand-preserves-native-pixels",
                delegate
                {
                    Page p = new Page(Asymmetric());
                    p.Resize(new Box(0, 0, 5, 6));
                    Assert(
                        p.Base.Crop(new Box(0, 0, 2, 3)).Data.SequenceEqual(Asymmetric().Data),
                        "흰 확장에서 픽셀이 리샘플링됐습니다."
                    );
                    Assert(p.Base.Crop(new Box(2, 0, 3, 6)).Data.All(b => b == 255), "흰 확장 영역이 다릅니다.");
                }
            );
            r.Check(
                "tabs-independent-history-selection-and-cloned-input",
                delegate
                {
                    Page p = RichPage();
                    Document a = new Document("A", p),
                        b = new Document("B", p);
                    Page before = b.Page.Clone();
                    a.Change(page =>
                    {
                        page.Base.Data[0] = 3;
                        page.Elements[0].Box.X = 2;
                        page.Selected = null;
                        page.Selection = null;
                    });
                    Assert(
                        a.Id != b.Id && a.Dirty && !b.Dirty && b.Page.Same(before) && !b.CanUndo,
                        "다른 탭에 변경이 번졌습니다."
                    );
                    a.Undo();
                    Assert(a.Page.Same(p) && !a.Dirty, "탭 A Undo가 원래 상태를 복구하지 않았습니다.");
                    a.Redo();
                    Assert(a.Page.Base.Data[0] == 3 && b.Page.Same(before), "탭별 Redo가 독립적이지 않습니다.");
                }
            );
            r.Check(
                "selection-only-does-not-dirty-file",
                delegate
                {
                    Document d = new Document("selection", RichPage());
                    d.Change(p =>
                    {
                        p.Selected = null;
                        p.Selection = null;
                    });
                    Assert(!d.Dirty && d.CanUndo, "선택 변경이 저장 Dirty를 만들었습니다.");
                    d.Undo();
                    Assert(d.Page.Selected.HasValue && d.Page.Selection != null, "선택 Undo가 다릅니다.");
                }
            );
            r.Check(
                "pixel-selection-native-size-overlap-move-and-undo",
                delegate
                {
                    Document d = new Document("pixels", Asymmetric());
                    Raster original = d.Page.Base.Clone();
                    d.Change(p => p.MovePixels(new Box(0, 0, 1, 2), 1, 1));
                    Assert(d.Page.Selection.W == 1 && d.Page.Selection.H == 2, "픽셀 선택 크기가 달라졌습니다.");
                    Assert(
                        d.Page.Base.Crop(new Box(1, 1, 1, 2))
                            .Data.SequenceEqual(original.Crop(new Box(0, 0, 1, 2)).Data),
                        "선택 이동 픽셀이 달라졌습니다."
                    );
                    Assert(
                        d.Page.Base.Crop(new Box(0, 0, 1, 2)).Data.All(b => b == 255),
                        "원래 선택 영역을 흰색으로 비우지 않았습니다."
                    );
                    d.Undo();
                    Assert(d.Page.Base.Same(original), "픽셀 이동 Undo가 다릅니다.");
                }
            );
            r.Check(
                "one-gesture-one-history-record",
                delegate
                {
                    Document d = new Document("gesture", RichPage());
                    Page before = d.Page.Clone();
                    for (int i = 0; i < 12; i++)
                        d.Page.Elements[0].Box.X++;
                    d.Record(before);
                    Assert(d.UndoCount == 1, "한 드래그가 여러 Undo로 기록됐습니다.");
                    d.Undo();
                    Assert(d.Page.Same(before), "gesture Undo가 다릅니다.");
                }
            );
            r.Check(
                "invalid-edit-rollback-retains-redo",
                delegate
                {
                    Document d = new Document("failure", RichPage());
                    d.Change(p => p.Base.Data[0] = 3);
                    d.Undo();
                    Page original = d.Page.Clone();
                    Reject(
                        delegate
                        {
                            d.Change(p => p.Elements[0].LineWidth = Double.NaN);
                        }
                    );
                    Assert(d.Page.Same(original) && d.CanRedo, "실패한 Change가 현재 상태 또는 Redo를 변경했습니다.");
                    Page before = d.Page.Clone();
                    d.Page.Selected = Guid.NewGuid();
                    Reject(
                        delegate
                        {
                            d.Record(before);
                        }
                    );
                    Assert(d.Page.Same(before), "실패한 Record가 live 변경을 복구하지 않았습니다.");
                    Page invalidBefore = before.Clone();
                    invalidBefore.Selected = Guid.NewGuid();
                    Reject(
                        delegate
                        {
                            d.Record(invalidBefore);
                        }
                    );
                    Assert(d.Page.Same(before), "잘못된 before 스냅샷이 현재 문서를 교체했습니다.");
                }
            );
            r.Check(
                "history-forty-steps-and-redo-invalidation",
                delegate
                {
                    Document d = new Document("history", new Raster(1, 1));
                    for (int i = 0; i < 45; i++)
                    {
                        int value = i;
                        d.Change(p => p.Base.Data[0] = (byte)value);
                    }
                    Assert(
                        d.UndoCount == 40 && d.HistoryBytes <= ImageLimits.MaxHistoryBytes,
                        "문서 이력 제한이 적용되지 않았습니다."
                    );
                    d.Undo();
                    d.Change(p => p.Base.Data[0] = 200);
                    Assert(!d.CanRedo, "새 편집이 Redo를 지우지 않았습니다.");
                }
            );
            r.Check(
                "editing-lock-preserves-current-and-history",
                delegate
                {
                    Document d = new Document("locked", RichPage());
                    Page before = d.Page.Clone();
                    d.EditingLocked = true;
                    d.Change(p => p.Base.Data[0] = 9);
                    d.Undo();
                    d.Redo();
                    Assert(d.Page.Same(before) && !d.CanUndo, "잠긴 문서가 변경됐습니다.");
                }
            );
            r.Check(
                "png-import-export-opaque-asymmetric",
                delegate
                {
                    Raster original = Asymmetric();
                    for (int i = 3; i < original.Data.Length; i += 4)
                        original.Data[i] = 255;
                    string path = Path.Combine(scratch, "pixels.png");
                    PageStore.SaveImage(new Page(original), path, "PNG");
                    Assert(original.Same(PageStore.LoadImage(path)), "PNG 픽셀/행/채널 왕복이 다릅니다.");
                }
            );
            r.Check(
                "png-premultiplied-alpha-with-codec-rounding",
                delegate
                {
                    Raster original = Asymmetric();
                    string path = Path.Combine(scratch, "alpha.png");
                    PageStore.SaveImage(new Page(original), path, "PNG");
                    Raster loaded = PageStore.LoadImage(path);
                    Assert(loaded.W == original.W && loaded.H == original.H, "PNG 크기가 다릅니다.");
                    for (int i = 0; i < loaded.Data.Length; i++)
                        Assert(
                            Math.Abs(loaded.Data[i] - original.Data[i]) <= 1,
                            "PNG 반투명 변환 오차가 1단계를 초과합니다."
                        );
                }
            );
            r.Check(
                "avalonia-independent-all-element-kinds-render",
                delegate
                {
                    foreach (string kind in new string[] { "image", "text", "rectangle", "ellipse", "line", "arrow" })
                    {
                        Page p = new Page(new Raster(120, 90));
                        p.Elements.Add(
                            new Element
                            {
                                Kind = kind,
                                Box = new Box(5 + p.Elements.Count * 3, 5, 65, 65),
                                Raster = kind == "image" ? Asymmetric() : null,
                                Text = "가Aa",
                                FontSize = 20,
                                TextBold = true,
                                TextItalic = true,
                                TextUnderline = true,
                                TextStrike = true,
                                Clip = new Box(0, 0, 100, 80),
                                Reverse = kind == "arrow",
                                Backwards = kind == "line",
                            }
                        );
                        Page snapshot = p.Clone();
                        Raster rendered = p.Render();
                        Assert(
                            rendered.W == 120 && rendered.H == 90 && rendered.Data.Any(b => b != 255),
                            "독립 요소가 렌더링되지 않았습니다: " + kind
                        );
                        Assert(p.Same(snapshot), "렌더링이 편집 요소를 변경했습니다: " + kind);
                    }
                }
            );
            r.Check(
                "image-clip-retains-pixels-outside-visible-region",
                delegate
                {
                    Page p = new Page(new Raster(8, 7));
                    p.Elements.Add(ImageElement());
                    Raster r1 = p.Render();
                    Assert(r1.Crop(new Box(0, 0, 2, 7)).Data.All(b => b == 255), "clip 바깥에 이미지가 그려졌습니다.");
                    Assert(p.Elements[0].Raster.Same(Asymmetric()), "clip이 원본 픽셀을 변경했습니다.");
                }
            );
            r.Check(
                "pen-highlight-eraser-inprocess",
                delegate
                {
                    Raster a = new Raster(32, 20);
                    a.Line(new Point(2, 3), new Point(24, 3), new Ink(0, 0, 0), 3, false);
                    Assert(a.Data.Any(b => b == 0), "펜이 그려지지 않았습니다.");
                    a.Line(new Point(2, 3), new Point(24, 3), new Ink(0, 0, 0), 5, true);
                    Assert(a.Data.All(b => b == 255), "흰 지우개가 동작하지 않았습니다.");
                    a.Highlight(new List<Point> { new Point(3, 10), new Point(23, 10) }, new Ink(0, 0, 0), 4);
                    Assert(a.Data.Any(b => b > 100 && b < 250), "형광펜 알파가 적용되지 않았습니다.");
                }
            );
            r.Check(
                "bounded-stroke-premultiplied-alpha-marker-union-and-new-stroke",
                delegate
                {
                    Raster transparent = new Raster(32, 20, new byte[32 * 20 * 4]);
                    transparent.Line(new Point(3, 4), new Point(20, 4), new Ink(0, 0, 1), 3, false);
                    for (int i = 0; i < transparent.Data.Length; i += 4)
                        Assert(
                            transparent.Data[i] <= transparent.Data[i + 3]
                                && transparent.Data[i + 1] <= transparent.Data[i + 3]
                                && transparent.Data[i + 2] <= transparent.Data[i + 3],
                            "펜이 premultiplied RGBA를 위반했습니다."
                        );
                    Raster once = new Raster(32, 20),
                        overlap = new Raster(32, 20);
                    Ink black = new Ink(0, 0, 0);
                    once.Highlight(new List<Point> { new Point(3, 10), new Point(25, 10) }, black, 4);
                    overlap.Highlight(
                        new List<Point> { new Point(3, 10), new Point(25, 10), new Point(3, 10), new Point(25, 10) },
                        black,
                        4
                    );
                    int pixel = (10 * 32 + 15) * 4;
                    Assert(
                        once.Data[pixel] == overlap.Data[pixel],
                        "한 형광펜 stroke가 겹치는 곳에 알파를 여러 번 합성했습니다."
                    );
                    overlap.Highlight(new List<Point> { new Point(3, 10), new Point(25, 10) }, black, 4);
                    Assert(
                        overlap.Data[pixel] < once.Data[pixel],
                        "독립 형광펜 stroke가 겹치는 곳에 합성되지 않았습니다."
                    );
                    Assert(
                        overlap.Crop(new Box(0, 0, 32, 5)).Data.All(b => b == 255),
                        "stroke 영향 영역 밖 픽셀이 변경됐습니다."
                    );
                    Reject(
                        delegate
                        {
                            once.Line(new Point(Double.NaN, 0), new Point(0, 0), black, 3, false);
                        }
                    );
                }
            );
            foreach (string format in new string[] { "JPEG", "BMP", "TIFF", "GIF" })
                r.Check(
                    format.ToLowerInvariant() + "-import-export-native-dimensions",
                    delegate
                    {
                        string path = Path.Combine(scratch, "native." + format.ToLowerInvariant());
                        PageStore.SaveImage(new Page(Asymmetric()), path, format);
                        Raster result = PageStore.LoadImage(path);
                        Assert(result.W == 2 && result.H == 3, "형식별 크기가 다릅니다: " + format);
                        if (format == "BMP" || format == "JPEG")
                            for (int i = 3; i < result.Data.Length; i += 4)
                                Assert(result.Data[i] == 255, "불투명 형식의 알파가 다릅니다.");
                    }
                );
            r.Check(
                "bmp-header-padding-bottom-up-and-white-flatten",
                delegate
                {
                    Raster original = new Raster(3, 2);
                    original.Stamp(Asymmetric(), 0, 0);
                    string path = Path.Combine(scratch, "odd.bmp");
                    PageStore.SaveImage(new Page(original), path, "BMP");
                    byte[] encoded = File.ReadAllBytes(path);
                    Assert(
                        encoded[0] == 'B'
                            && encoded[1] == 'M'
                            && encoded.Length == 78
                            && BitConverter.ToInt32(encoded, 10) == 54
                            && BitConverter.ToInt32(encoded, 18) == 3
                            && BitConverter.ToInt32(encoded, 22) == 2,
                        "BMP 헤더/행 패딩이 다릅니다."
                    );
                    Raster decoded = PageStore.LoadImage(path);
                    for (int i = 0; i < original.Data.Length; i += 4)
                    {
                        int white = 255 - original.Data[i + 3];
                        for (int channel = 0; channel < 3; channel++)
                            Assert(
                                decoded.Data[i + channel] == Math.Min(255, original.Data[i + channel] + white),
                                "BMP 행/채널/흰 합성이 다릅니다."
                            );
                    }
                }
            );
            r.Check(
                "gif-palette-transparency-block-and-clear-boundaries",
                delegate
                {
                    Raster exact = new Raster(255, 3);
                    for (int y = 0; y < exact.H; y++)
                    for (int x = 0; x < exact.W; x++)
                    {
                        int i = (y * exact.W + x) * 4;
                        exact.Data[i] = (byte)x;
                        exact.Data[i + 1] = 23;
                        exact.Data[i + 2] = 47;
                    }
                    string path = Path.Combine(scratch, "palette.gif");
                    PageStore.SaveImage(new Page(exact), path, "GIF");
                    byte[] header = File.ReadAllBytes(path);
                    Assert(
                        Encoding.ASCII.GetString(header, 0, 6) == "GIF89a"
                            && header[header.Length - 1] == 0x3b
                            && exact.Same(PageStore.LoadImage(path)),
                        "255색 GIF/행/LZW/서브블록 경계가 다릅니다."
                    );
                    Raster fullPalette = new Raster(256, 2);
                    for (int i = 0; i < fullPalette.Data.Length; i += 4)
                    {
                        fullPalette.Data[i] = (byte)(i / 4);
                        fullPalette.Data[i + 1] = 29;
                        fullPalette.Data[i + 2] = 73;
                    }
                    PageStore.SaveImage(new Page(fullPalette), path, "GIF");
                    Assert(
                        fullPalette.Same(PageStore.LoadImage(path)),
                        "불투명 256색 GIF에서 불필요한 양자화가 발생했습니다."
                    );
                    Raster many = new Raster(257, 3);
                    for (int i = 0; i < many.Data.Length; i += 4)
                    {
                        int pixel = i / 4;
                        many.Data[i] = (byte)pixel;
                        many.Data[i + 1] = (byte)(pixel / 256);
                        many.Data[i + 2] = 240;
                    }
                    Array.Clear(many.Data, 0, 4);
                    PageStore.SaveImage(new Page(many), path, "GIF");
                    Raster decoded = PageStore.LoadImage(path);
                    Assert(
                        decoded.W == 257
                            && decoded.H == 3
                            && decoded.Data.Take(4).All(b => b == 0)
                            && decoded.Data.Skip(4).Where((b, i) => i % 4 == 3).All(b => b == 255),
                        "GIF 양자화/투명 인덱스가 다릅니다."
                    );
                }
            );
            r.Check(
                "tiff-signature-top-left-associated-alpha-exact",
                delegate
                {
                    string path = Path.Combine(scratch, "signature-only.bin");
                    Raster original = Asymmetric();
                    PageStore.SaveImage(new Page(original), path, "TIFF");
                    using (FileStream stream = File.OpenRead(path))
                        Assert(ImageCodec.IsTiff(stream) && stream.Position == 0, "TIFF 헤더/스트림 위치가 다릅니다.");
                    Assert(
                        original.Same(PageStore.LoadImage(path)),
                        "TIFF premultiplied RGBA/알파/행 방향이 다릅니다."
                    );
                }
            );
            r.Check(
                "extra-codec-write-failure-preserves-target-and-removes-temp",
                delegate
                {
                    foreach (string format in new string[] { "BMP", "TIFF", "GIF" })
                    {
                        string path = Path.Combine(scratch, "codec-failure." + format.ToLowerInvariant());
                        byte[] original = new byte[] { 7, 11, 23 };
                        File.WriteAllBytes(path, original);
                        Reject(
                            delegate
                            {
                                PageStore.AtomicWrite(path, s =>
                                    ImageCodec.Write(Asymmetric(), new FailingWriteStream(s, 16), format)
                                );
                            }
                        );
                        Assert(
                            original.SequenceEqual(File.ReadAllBytes(path))
                                && Directory.GetFiles(scratch, ".pickcanvas-*.tmp").Length == 0,
                            "코덱 실패 후 대상/임시 파일이 보존되지 않았습니다: " + format
                        );
                    }
                }
            );
            r.Check(
                "webp-lossless-alpha-lossy-size-and-failure-preserves-target",
                delegate
                {
                    Raster original = Asymmetric();
                    string path = Path.Combine(scratch, "alpha.webp");
                    PageStore.SaveImage(new Page(original), path, "WEBP", 1);
                    byte[] file = File.ReadAllBytes(path);
                    Raster loaded = PageStore.LoadImage(path);
                    Assert(
                        Encoding.ASCII.GetString(file, 0, 4) == "RIFF"
                            && Encoding.ASCII.GetString(file, 8, 4) == "WEBP"
                            && loaded.W == 2
                            && loaded.H == 3,
                        "WebP 헤더/크기가 다릅니다."
                    );
                    for (int i = 0; i < loaded.Data.Length; i++)
                        Assert(
                            Math.Abs(loaded.Data[i] - original.Data[i]) <= 1,
                            "무손실 WebP의 반투명 변환 오차가 1단계를 초과합니다."
                        );
                    Raster noise = new Raster(96, 64);
                    Random random = new Random(7);
                    for (int i = 0; i < noise.Data.Length; i++)
                        if (i % 4 != 3)
                            noise.Data[i] = (byte)random.Next(256);
                    PageStore.SaveImage(new Page(noise), path, "WEBP", 1);
                    long exact = new FileInfo(path).Length;
                    Assert(noise.Same(PageStore.LoadImage(path)), "불투명 무손실 WebP 왕복이 다릅니다.");
                    PageStore.SaveImage(new Page(noise), path, "WEBP", .5);
                    Raster lossy = PageStore.LoadImage(path);
                    Assert(
                        lossy.W == 96 && lossy.H == 64 && !lossy.Same(noise) && new FileInfo(path).Length < exact,
                        "WebP 품질이 적용되지 않았습니다."
                    );
                    byte[] kept = File.ReadAllBytes(path);
                    Reject(
                        delegate
                        {
                            PageStore.SaveImage(new Page(noise), path, "WEBP", Double.NaN);
                        }
                    );
                    Assert(
                        kept.SequenceEqual(File.ReadAllBytes(path))
                            && Directory.GetFiles(scratch, ".pickcanvas-*.tmp").Length == 0,
                        "실패한 WebP 저장이 대상/임시 파일을 바꿨습니다."
                    );
                }
            );
            r.Check(
                "jpeg-exif-eight-orientations-upright-and-jfif",
                delegate
                {
                    // 저장된 네 귀퉁이: 빨강·초록 / 파랑·검정. 방향마다 바로 세웠을 때의 좌상·우상·좌하·우하를 손으로 적은 표와 비교한다.
                    Raster stored = new Raster(64, 32);
                    for (int y = 0; y < 32; y++)
                    for (int x = 0; x < 64; x++)
                    {
                        int i = (y * 64 + x) * 4;
                        bool right = x >= 32,
                            low = y >= 16;
                        stored.Data[i] = (byte)(!right && !low ? 255 : 0);
                        stored.Data[i + 1] = (byte)(right && !low ? 255 : 0);
                        stored.Data[i + 2] = (byte)(!right && low ? 255 : 0);
                    }
                    string plain = Path.Combine(scratch, "plain.jpg");
                    PageStore.SaveImage(new Page(stored), plain, "JPEG", 1);
                    byte[] jpeg = File.ReadAllBytes(plain);
                    string[] expected = { "RGBK", "GRKB", "KBGR", "BKRG", "RBGK", "BRKG", "KGBR", "GKRB" };
                    for (int n = 1; n <= 8; n++)
                    {
                        byte[] exif =
                        {
                            0xff,
                            0xe1,
                            0,
                            34,
                            69,
                            120,
                            105,
                            102,
                            0,
                            0,
                            73,
                            73,
                            42,
                            0,
                            8,
                            0,
                            0,
                            0,
                            1,
                            0,
                            0x12,
                            1,
                            3,
                            0,
                            1,
                            0,
                            0,
                            0,
                            (byte)n,
                            0,
                            0,
                            0,
                            0,
                            0,
                            0,
                            0,
                        };
                        string path = Path.Combine(scratch, "turned-" + n + ".jfif");
                        File.WriteAllBytes(path, jpeg.Take(2).Concat(exif).Concat(jpeg.Skip(2)).ToArray());
                        Raster upright = PageStore.LoadImage(path);
                        Assert(
                            upright.W == (n > 4 ? 32 : 64) && upright.H == (n > 4 ? 64 : 32),
                            "방향 " + n + "의 크기가 다릅니다: " + upright.W + "x" + upright.H
                        );
                        char At(int x, int y)
                        {
                            int i = (y * upright.W + x) * 4;
                            byte[] d = upright.Data;
                            return d[i] > 180 ? 'R'
                                : d[i + 1] > 180 ? 'G'
                                : d[i + 2] > 180 ? 'B'
                                : 'K';
                        }
                        string actual = new string(
                            new[]
                            {
                                At(6, 6),
                                At(upright.W - 7, 6),
                                At(6, upright.H - 7),
                                At(upright.W - 7, upright.H - 7),
                            }
                        );
                        Assert(actual == expected[n - 1], "방향 " + n + "의 배치가 다릅니다: " + actual);
                    }
                }
            );
            r.Check(
                "unsupported-export-and-invalid-quality-rejected",
                delegate
                {
                    Reject(
                        delegate
                        {
                            PageStore.SaveImage(RichPage(), Path.Combine(scratch, "unsupported.avif"), "AVIF");
                        }
                    );
                    Reject(
                        delegate
                        {
                            PageStore.SaveImage(RichPage(), Path.Combine(scratch, "quality.png"), "PNG", Double.NaN);
                        }
                    );
                }
            );

            if (
                OperatingSystem.IsMacOS()
                && File.Exists(Environment.GetEnvironmentVariable("PICKCANVAS_CAPTURE_HELPER"))
            )
                r.Check(
                    "mac-heic-isolated-helper-richpage-white-alpha-quality-cancel",
                    delegate
                    {
                        Page page = RichPage(),
                            before = page.Clone();
                        string path = Path.Combine(scratch, "rich-native.heic");
                        PageStore.SaveImageAsync(page, path, "HEIC", .95).GetAwaiter().GetResult();
                        Raster loaded;
                        SynchronizationContext oldContext = SynchronizationContext.Current;
                        ImageIoContext imageContext = new ImageIoContext();
                        try
                        {
                            SynchronizationContext.SetSynchronizationContext(imageContext);
                            loaded = PageStore.LoadImage(path);
                        }
                        finally
                        {
                            SynchronizationContext.SetSynchronizationContext(oldContext);
                        }
                        Assert(
                            imageContext.Posts == 0,
                            "동기 HEIC decoder가 호출자/UI context로 pipe continuation을 보냈습니다."
                        );
                        Assert(
                            loaded.W == page.W && loaded.H == page.H && page.Same(before),
                            "HEIC 왕복 차원 또는 편집 원본이 다릅니다."
                        );
                        for (int i = 3; i < loaded.Data.Length; i += 4)
                            Assert(loaded.Data[i] == 255, "HEIC 합성 결과가 불투명하지 않습니다.");
                        byte[] encoded = File.ReadAllBytes(path);
                        Reject(() => PageStore.SaveImageAsync(page, path, "HEIC", Double.NaN).GetAwaiter().GetResult());
                        Assert(
                            encoded.SequenceEqual(File.ReadAllBytes(path)),
                            "NaN 품질 거절이 기존 HEIC를 바꿨습니다."
                        );
                        using (CancellationTokenSource canceled = new CancellationTokenSource())
                        {
                            canceled.Cancel();
                            bool rejected = false;
                            try
                            {
                                PageStore
                                    .SaveImageAsync(page, path, "HEIC", .9, canceled.Token)
                                    .GetAwaiter()
                                    .GetResult();
                            }
                            catch (OperationCanceledException)
                            {
                                rejected = true;
                            }
                            Assert(
                                rejected && encoded.SequenceEqual(File.ReadAllBytes(path)),
                                "취소된 HEIC 저장이 기존 파일을 바꿨습니다."
                            );
                        }
                        Page transparent = new Page(new Raster(32, 24, new byte[32 * 24 * 4]));
                        string whitePath = Path.Combine(scratch, "transparent-white.heic");
                        PageStore.SaveImageAsync(transparent, whitePath, "HEIC", 1).GetAwaiter().GetResult();
                        Raster white = PageStore.LoadImage(whitePath);
                        Assert(white.W == 32 && white.H == 24, "투명 HEIC 왕복 차원이 다릅니다.");
                        for (int i = 0; i < white.Data.Length; i += 4)
                            Assert(
                                white.Data[i] >= 248
                                    && white.Data[i + 1] >= 248
                                    && white.Data[i + 2] >= 248
                                    && white.Data[i + 3] == 255,
                                "투명 픽셀의 HEIC 흰 합성이 다릅니다."
                            );
                        Assert(transparent.Base.Data.All(x => x == 0), "HEIC 흰 합성이 원본 투명 픽셀을 바꿨습니다.");
                    }
                );
            else
                r.Skip(
                    "mac-heic-isolated-helper-richpage-white-alpha-quality-cancel",
                    "macOS와 명시적으로 지정한 PICKCANVAS_CAPTURE_HELPER 격리 helper가 필요합니다. 실제 사용자 파일은 읽지 않습니다."
                );
            r.Check(
                "atomic-write-injected-failure-keeps-old-and-cleans-temp",
                delegate
                {
                    string path = Path.Combine(scratch, "atomic.pickcanvas");
                    PageStore.SaveProject(RichPage(), path);
                    byte[] old = File.ReadAllBytes(path);
                    Reject(
                        delegate
                        {
                            PageStore.AtomicWrite(
                                path,
                                delegate(Stream stream)
                                {
                                    stream.WriteByte(17);
                                    throw new IOException("fixture-write-failure");
                                }
                            );
                        }
                    );
                    Assert(old.SequenceEqual(File.ReadAllBytes(path)), "실패한 저장이 원래 파일을 변경했습니다.");
                    Assert(
                        Directory.GetFiles(scratch, ".pickcanvas-*.tmp").Length == 0,
                        "실패한 임시 파일이 남았습니다."
                    );
                }
            );
            if (OperatingSystem.IsWindows())
                r.Check(
                    "atomic-replace-locked-target-does-not-clear-dirty",
                    delegate
                    {
                        string path = Path.Combine(scratch, "locked.pickcanvas");
                        Document d = new Document("save", RichPage());
                        d.SaveProject(path);
                        byte[] before = File.ReadAllBytes(path);
                        d.Change(p => p.Base.Data[0] = 7);
                        using (FileStream locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                            Reject(
                                delegate
                                {
                                    d.SaveProject(path);
                                }
                            );
                        Assert(
                            d.Dirty && before.SequenceEqual(File.ReadAllBytes(path)),
                            "저장 실패 후 Dirty 또는 기존 파일이 손실됐습니다."
                        );
                        d.SaveProject(path);
                        Assert(!d.Dirty && PageStore.Load(path).Same(d.Page), "저장 성공 후 상태가 다릅니다.");
                    }
                );
            else
                r.Skip(
                    "atomic-replace-locked-target-does-not-clear-dirty",
                    "Windows FileShare.None의 파일 교체 거절 계약 전용 검사입니다. 이 OS의 rename/열린 파일 의미를 Windows와 동일하다고 판정하지 않습니다."
                );
            r.Check(
                "invalid-page-save-leaves-existing-file-intact",
                delegate
                {
                    string path = Path.Combine(scratch, "invalid-save.pickcanvas");
                    Page p = RichPage();
                    PageStore.SaveProject(p, path);
                    byte[] before = File.ReadAllBytes(path);
                    p.Selected = Guid.NewGuid();
                    Reject(
                        delegate
                        {
                            PageStore.SaveProject(p, path);
                        }
                    );
                    Assert(before.SequenceEqual(File.ReadAllBytes(path)), "검증 실패 후 기존 파일이 바뀌었습니다.");
                }
            );
            r.Check(
                "missing-directory-save-keeps-dirty",
                delegate
                {
                    Document d = new Document("missing", Asymmetric());
                    d.RequiresInitialSave = true;
                    Reject(
                        delegate
                        {
                            d.SaveProject(Path.Combine(scratch, "absent", "new.pickcanvas"));
                        }
                    );
                    Assert(d.Dirty, "실패한 저장이 미저장 상태를 해제했습니다.");
                }
            );
            r.Check(
                "malformed-project-input-rejection",
                delegate
                {
                    string valid = Json.Serializer().Serialize(Json.WritePage(RichPage()));
                    List<string> invalid = new List<string>
                    {
                        "{",
                        "[]",
                        "{}",
                        valid.Replace("\"data\":\"", "\"data\":\"!"),
                        valid.Replace("\"w\":8", "\"w\":0"),
                        valid.Replace("\"kind\":\"image\"", "\"kind\":\"future-kind\""),
                        valid.Replace("\"r\":0.12", "\"r\":9"),
                        valid.Replace("\"reverse\":false", "\"reverse\":\"false\""),
                    };
                    for (int i = 0; i < invalid.Count; i++)
                    {
                        string path = Path.Combine(scratch, "invalid-" + i + ".pickcanvas");
                        File.WriteAllText(path, invalid[i], new UTF8Encoding(false));
                        Reject(
                            delegate
                            {
                                PageStore.Load(path);
                            }
                        );
                    }
                }
            );
            r.Check(
                "duplicate-uuid-and-invalid-selection-rejection",
                delegate
                {
                    Page p = RichPage();
                    p.Elements.Add(p.Elements[0].Clone());
                    Reject(p.Validate);
                    p = RichPage();
                    p.Selected = Guid.NewGuid();
                    Reject(p.Validate);
                    p = RichPage();
                    p.Elements[0].FontFamily = "bad\nfont";
                    Reject(p.Validate);
                }
            );
            r.Check(
                "dimension-raster-and-project-file-exact-boundaries",
                delegate
                {
                    Assert(
                        ImageLimits.ByteCount(12000, 2796) <= ImageLimits.MaxRasterBytes,
                        "유효한 한계 크기를 거절했습니다."
                    );
                    Reject(
                        delegate
                        {
                            ImageLimits.ByteCount(12001, 1);
                        }
                    );
                    Reject(
                        delegate
                        {
                            ImageLimits.ByteCount(12000, 2797);
                        }
                    );
                    Reject(
                        delegate
                        {
                            ImageLimits.ByteCount(0, 1);
                        }
                    );
                    Reject(
                        delegate
                        {
                            new Raster(2, 2, new byte[4]);
                        }
                    );
                    ImageLimits.CheckFileLength(ImageLimits.MaxProjectFileBytes);
                    Reject(
                        delegate
                        {
                            ImageLimits.CheckFileLength(ImageLimits.MaxProjectFileBytes + 1);
                        }
                    );
                    ImageLimits.Reserve(ImageLimits.MaxWorkspaceBytes);
                    Reject(
                        delegate
                        {
                            ImageLimits.Reserve(ImageLimits.MaxWorkspaceBytes + 1);
                        }
                    );
                }
            );
            r.Check(
                "oversize-file-rejected-before-reading-and-unchanged",
                delegate
                {
                    string path = Path.Combine(scratch, "oversize.pickcanvas");
                    using (FileStream stream = File.Create(path))
                        stream.SetLength(ImageLimits.MaxProjectFileBytes + 1);
                    Reject(
                        delegate
                        {
                            PageStore.Load(path);
                        }
                    );
                    Assert(
                        new FileInfo(path).Length == ImageLimits.MaxProjectFileBytes + 1,
                        "실패한 읽기가 파일을 변경했습니다."
                    );
                    File.Delete(path);
                }
            );
            r.Check(
                "2000x2000-save-reclaims-history-without-changing-document",
                delegate
                {
                    foreach (string format in new[] { "PNG", "project" })
                        using (Document document = new Document("budget-fixture", new Raster(2000, 2000)))
                        {
                            for (int i = 0; i < 6; i++)
                            {
                                int n = i;
                                document.Change(page =>
                                    page.Elements.Add(
                                        new Element
                                        {
                                            Kind = "rectangle",
                                            Box = new Box(40 + n * 30, 50 + n * 20, 100, 80),
                                            Ink = new Ink(1, 0, 0),
                                        }
                                    )
                                );
                            }
                            Page snapshot = document.Page.Clone();
                            int undo = document.UndoCount;
                            long original = Document.ExternalRetainedBytes;
                            long bytesBefore = 0;
                            try
                            {
                                Document.ExternalRetainedBytes = original + snapshot.MemoryBytes;
                                Document.ExternalRetainedBytes +=
                                    ImageLimits.MaxWorkspaceBytes - Document.WorkspaceBytes - 2 * 1024 * 1024;
                                bytesBefore = Document.WorkspaceBytes;
                                string path = Path.Combine(
                                    scratch,
                                    "budget-2000." + (format == "PNG" ? "png" : "pickcanvas")
                                );
                                if (format == "PNG")
                                    PageStore.SaveImageAsync(snapshot, path, "PNG").GetAwaiter().GetResult();
                                else
                                    PageStore.SaveProjectAsync(snapshot, path).GetAwaiter().GetResult();
                                Assert(File.Exists(path) && new FileInfo(path).Length > 0, "자체2000 저장 실패");
                                Assert(
                                    document.Page.Same(snapshot) && document.UndoCount < undo,
                                    "저장 여유 확보가 문서를 바꾸거나 회수 가능한 Undo를 정리하지 않았습니다."
                                );
                                Assert(Document.WorkspaceBytes <= ImageLimits.MaxWorkspaceBytes, "논리 한도 초과");
                                File.WriteAllText(
                                    Path.Combine(scratch, "budget-2000-" + format + ".json"),
                                    System.Text.Json.JsonSerializer.Serialize(
                                        new
                                        {
                                            format,
                                            width = 2000,
                                            height = 2000,
                                            rgbaBytes = 16000000,
                                            shapeCount = 6,
                                            externalPressureSimulated = true,
                                            logicalBefore = bytesBefore,
                                            logicalAfter = Document.WorkspaceBytes,
                                            undoBefore = undo,
                                            undoAfter = document.UndoCount,
                                            originalPreserved = document.Page.Same(snapshot),
                                        }
                                    )
                                );
                            }
                            finally
                            {
                                Document.ExternalRetainedBytes = original;
                            }
                        }
                }
            );
            r.Check(
                "render-budget-failure-preserves-document-and-recovers",
                delegate
                {
                    EditorWindow window = new EditorWindow(Path.Combine(scratch, "render-budget"), false);
                    long original = Document.ExternalRetainedBytes;
                    try
                    {
                        window.PasteRaster(new Raster(64, 64), true);
                        Page before = window.Active.Document.Page.Clone();
                        int undo = window.Active.Document.UndoCount;
                        Document.ExternalRetainedBytes += ImageLimits.MaxWorkspaceBytes - Document.WorkspaceBytes - 8;
                        using (
                            var target = new Avalonia.Media.Imaging.RenderTargetBitmap(
                                new PixelSize(180, 140),
                                new Vector(96, 96)
                            )
                        )
                        using (var dc = target.CreateDrawingContext())
                            window.Canvas.Render(dc);
                        var error = typeof(CanvasView).GetProperty(
                            "RenderFailure",
                            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic
                        );
                        Assert(
                            !String.IsNullOrEmpty(error?.GetValue(window.Canvas) as string),
                            "렌더 실패 안내 상태 누락"
                        );
                        Document.ExternalRetainedBytes = original;
                        long beforeCache = Document.WorkspaceBytes;
                        using (
                            var target = new Avalonia.Media.Imaging.RenderTargetBitmap(
                                new PixelSize(180, 140),
                                new Vector(96, 96)
                            )
                        )
                        using (var dc = target.CreateDrawingContext())
                            window.Canvas.Render(dc);
                        Assert(
                            Document.WorkspaceBytes >= beforeCache + 64 * 64 * 4,
                            "화면 캐시의 native 픽셀이 전체 논리 예약에서 빠졌습니다."
                        );
                        Assert(
                            error.GetValue(window.Canvas) == null
                                && window.Active.Document.Page.Same(before)
                                && window.Active.Document.UndoCount == undo,
                            "렌더 재개/문서/Undo 불변 실패"
                        );
                        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    }
                    finally
                    {
                        window.Canvas.ClearCache();
                        foreach (TabEntry entry in window.Entries)
                            entry.Document?.Release();
                        window.Entries.Clear();
                        Document.ExternalRetainedBytes = original;
                    }
                }
            );
            r.Check(
                "save-pressure-without-reclaimable-history-preserves-file-and-state",
                delegate
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    using (Document document = new Document("nonreclaimable", new Raster(64, 64)))
                    {
                        document.RequiresInitialSave = true;
                        Page snapshot = document.Page.Clone();
                        long original = Document.ExternalRetainedBytes;
                        string path = Path.Combine(scratch, "nonreclaimable.png");
                        byte[] sentinel = { 1, 2, 3, 4 };
                        File.WriteAllBytes(path, sentinel);
                        try
                        {
                            Document.ExternalRetainedBytes +=
                                ImageLimits.MaxWorkspaceBytes - Document.WorkspaceBytes - 1024;
                            Reject(() => PageStore.SaveImageAsync(snapshot, path, "PNG").GetAwaiter().GetResult());
                            Assert(
                                document.Page.Same(snapshot)
                                    && document.Dirty
                                    && document.UndoCount == 0
                                    && document.RedoCount == 0
                                    && sentinel.SequenceEqual(File.ReadAllBytes(path)),
                                "비회수 압력 거절이 문서·저장 상태·파일을 바꿨습니다."
                            );
                        }
                        finally
                        {
                            Document.ExternalRetainedBytes = original;
                        }
                    }
                }
            );
            r.Check(
                "held-project-reserves-nested-metadata-and-cancellation-releases-budget",
                delegate
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    Page page = RichPage();
                    page.Elements[0].Box.Extra["future"] = Enumerable.Repeat<object>(null, 100000).ToList();
                    long original = Document.ExternalRetainedBytes;
                    try
                    {
                        Document.ExternalRetainedBytes += page.MemoryBytes;
                        Document.ExternalRetainedBytes +=
                            ImageLimits.MaxWorkspaceBytes - Document.WorkspaceBytes - 2 * 1024 * 1024;
                        Reject(() =>
                            PageStore
                                .SaveHeldProjectAsync(page, Path.Combine(scratch, "metadata-budget.pickcanvas"))
                                .GetAwaiter()
                                .GetResult()
                        );
                        Document.ExternalRetainedBytes = original;
                        long before = Document.WorkspaceBytes;
                        using (CancellationTokenSource cancel = new CancellationTokenSource())
                        {
                            cancel.Cancel();
                            bool canceled = false;
                            try
                            {
                                PageStore
                                    .SaveHeldProjectAsync(
                                        page,
                                        Path.Combine(scratch, "metadata-cancel.pickcanvas"),
                                        cancel.Token
                                    )
                                    .GetAwaiter()
                                    .GetResult();
                            }
                            catch (OperationCanceledException)
                            {
                                canceled = true;
                            }
                            Assert(canceled && Document.WorkspaceBytes == before, "취소 전 프로젝트 예약 누수");
                        }
                    }
                    finally
                    {
                        Document.ExternalRetainedBytes = original;
                    }
                }
            );
            r.Check(
                "owned-save-snapshot-adoption-avoids-second-raster-copy",
                delegate
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    using (Document document = new Document("owned-save", new Raster(2000, 2000)))
                    {
                        document.Change(p =>
                            p.Elements.Add(new Element { Kind = "rectangle", Box = new Box(20, 30, 60, 40) })
                        );
                        Page snapshot = document.Page.Clone();
                        document.RequiresInitialSave = true;
                        long original = Document.ExternalRetainedBytes;
                        try
                        {
                            while (document.DropOldestHistory()) { }
                            Document.ExternalRetainedBytes +=
                                ImageLimits.MaxWorkspaceBytes - Document.WorkspaceBytes - 1024;
                            long allocated = GC.GetAllocatedBytesForCurrentThread();
                            document.AdoptSavedSnapshot(snapshot);
                            allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
                            Assert(
                                !document.Dirty && allocated < 1024 * 1024,
                                "저장 완료가 전체 픽셀을 다시 복제하거나 저장 상태를 잃었습니다."
                            );
                            Document.ExternalRetainedBytes = original;
                            document.Change(p => p.Elements[0].Box.X++);
                            Assert(
                                document.Dirty && snapshot.Elements[0].Box.X == 20,
                                "저장 이후 편집이 저장 기준을 변경했습니다."
                            );
                        }
                        finally
                        {
                            Document.ExternalRetainedBytes = original;
                        }
                    }
                }
            );
            r.Check(
                "render-budget-failure-cancels-active-gesture",
                delegate
                {
                    EditorWindow window = new EditorWindow(Path.Combine(scratch, "gesture-budget"), false);
                    long original = Document.ExternalRetainedBytes;
                    try
                    {
                        Document doc = window.Active.Document;
                        doc.Change(p =>
                        {
                            Element e = new Element { Kind = "rectangle", Box = new Box(20, 30, 60, 40) };
                            p.Elements.Add(e);
                            p.Selected = e.Id;
                        });
                        while (doc.DropOldestHistory()) { }
                        Page before = doc.Page.Clone();
                        int undo = doc.UndoCount;
                        window.Canvas.FixtureBegin("move", new Point(40, 45));
                        window.Canvas.FixtureMove(new Point(50, 55));
                        Document.ExternalRetainedBytes += ImageLimits.MaxWorkspaceBytes - Document.WorkspaceBytes - 8;
                        using (
                            var target = new Avalonia.Media.Imaging.RenderTargetBitmap(
                                new PixelSize(180, 140),
                                new Vector(96, 96)
                            )
                        )
                        using (var dc = target.CreateDrawingContext())
                            window.Canvas.Render(dc);
                        Assert(window.Canvas.RenderFailure != null, "렌더 실패 재현 누락");
                        Document.ExternalRetainedBytes = original;
                        window.Canvas.FixtureMove(new Point(70, 75));
                        window.Canvas.FixtureEnd(new Point(70, 75));
                        Assert(
                            !window.Canvas.HasGesture && doc.Page.Same(before) && doc.UndoCount == undo,
                            "보이지 않는 canvas의 진행중 드래그가 문서/Undo를 확정했습니다."
                        );
                    }
                    finally
                    {
                        window.Canvas.Cancel();
                        window.Canvas.ClearCache();
                        foreach (TabEntry entry in window.Entries)
                            entry.Document?.Release();
                        window.Entries.Clear();
                        Document.ExternalRetainedBytes = original;
                    }
                }
            );
            r.Check(
                "dense-known-metadata-write-admission-covers-map-allocation",
                delegate
                {
                    Page dense = new Page(new Raster(1, 1));
                    for (int i = 0; i < 10000; i++)
                        dense.Elements.Add(
                            new Element
                            {
                                Kind = "rectangle",
                                Box = new Box(0, 0, 1, 1),
                                Clip = new Box(0, 0, 1, 1),
                                Ink = new Ink(1, 0, 0),
                                Text = "",
                                Backwards = false,
                                LineWidth = 1,
                                FontSize = 12,
                                FontFamily = "x",
                                TextBold = false,
                                TextItalic = false,
                                TextUnderline = false,
                                TextStrike = false,
                                TextBackground = new Ink(1, 1, 1),
                                LineHorizontal = false,
                                LineVertical = false,
                            }
                        );
                    dense.Validate();
                    var method = typeof(PageStore).GetMethod(
                        "ProjectWriteBytes",
                        System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic
                    );
                    long admitted = (long)method.Invoke(null, new object[] { dense, true });
                    Json.WritePage(new Page(new Raster(1, 1)));
                    long start = GC.GetAllocatedBytesForCurrentThread();
                    var map = Json.WritePage(dense);
                    long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
                    GC.KeepAlive(map);
                    File.WriteAllText(
                        Path.Combine(scratch, "dense-metadata-allocation.json"),
                        System.Text.Json.JsonSerializer.Serialize(
                            new
                            {
                                elements = 10000,
                                logicalMetadata = dense.MemoryBytes - dense.RasterBytes,
                                admitted,
                                allocated,
                                scope = "own dense known-field map; allocated bytes include discarded map growth",
                            }
                        )
                    );
                    Assert(
                        admitted >= allocated,
                        "metadata 예약이 실제 known-field map 준비 할당보다 작습니다: " + admitted + " < " + allocated
                    );
                    Page paths = new Page(new Raster(1, 1));
                    Element painted = new Element { Kind = "rectangle", Box = new Box(0, 0, 1, 1) };
                    paths.Elements.Add(painted);
                    for (int i = 0; i < 4096; i++)
                        painted.Erasures.Add(new Erasure { RX = .1, RY = .1 });
                    PaintStroke stroke = new PaintStroke { RX = .1, RY = .1 };
                    for (int i = 0; i < 16384; i++)
                        stroke.Points.Add(new PaintPoint { X = .2, Y = .2 });
                    painted.Paints.Add(stroke);
                    paths.Validate();
                    admitted = (long)method.Invoke(null, new object[] { paths, true });
                    start = GC.GetAllocatedBytesForCurrentThread();
                    map = Json.WritePage(paths);
                    allocated = GC.GetAllocatedBytesForCurrentThread() - start;
                    GC.KeepAlive(map);
                    Assert(admitted >= allocated, "마스크/획 metadata 준비 할당이 예약을 초과했습니다.");
                }
            );
            r.Check(
                "render-cache-repeat-replace-two-canvases-and-idempotent-release",
                delegate
                {
                    EditorWindow first = new EditorWindow(Path.Combine(scratch, "cache-first"), false),
                        second = new EditorWindow(Path.Combine(scratch, "cache-second"), false);
                    Action<CanvasView> render = c =>
                    {
                        using (
                            var target = new Avalonia.Media.Imaging.RenderTargetBitmap(
                                new PixelSize(180, 140),
                                new Vector(96, 96)
                            )
                        )
                        using (var dc = target.CreateDrawingContext())
                            c.Render(dc);
                    };
                    try
                    {
                        first.PasteRaster(new Raster(64, 64), true);
                        second.PasteRaster(new Raster(32, 32), true);
                        long baseline = Document.WorkspaceBytes;
                        render(first.Canvas);
                        Assert(Document.WorkspaceBytes == baseline + 64 * 64 * 4, "첫 화면 캐시 예약 불일치");
                        render(first.Canvas);
                        Assert(Document.WorkspaceBytes == baseline + 64 * 64 * 4, "반복 프레임 중복 예약");
                        render(second.Canvas);
                        Assert(
                            Document.WorkspaceBytes == baseline + (64 * 64 + 32 * 32) * 4,
                            "두 canvas 캐시 독립 예약 누락"
                        );
                        first.Canvas.ClearCache();
                        first.Canvas.ClearCache();
                        Assert(
                            Document.WorkspaceBytes == baseline + 32 * 32 * 4,
                            "중복 해제 또는 다른 canvas 예약 손실"
                        );
                        second.Canvas.ClearCache();
                        Assert(Document.WorkspaceBytes == baseline, "최종 캐시 해제 누락");
                        render(first.Canvas);
                        first.Active.Document.Change(p => p.Base = new Raster(16, 16));
                        baseline = Document.WorkspaceBytes - 64 * 64 * 4;
                        render(first.Canvas);
                        Assert(Document.WorkspaceBytes == baseline + 16 * 16 * 4, "base 교체 후 이전 캐시 예약 잔류");
                        first.Canvas.ClearCache();
                        Assert(Document.WorkspaceBytes == baseline, "교체 캐시 해제 누락");
                        Document doc = first.Active.Document;
                        doc.Change(p =>
                            p.Elements.Add(
                                new Element
                                {
                                    Kind = "image",
                                    Box = new Box(0, 0, 2, 2),
                                    Raster = new Raster(2, 2),
                                }
                            )
                        );
                        Raster image = doc.Page.Elements[0].Raster;
                        byte[] original = image.Data;
                        try
                        {
                            typeof(Raster).GetProperty("Data").SetValue(image, new byte[4]);
                            bool raised = false;
                            try
                            {
                                render(first.Canvas);
                            }
                            catch (InvalidDataException error)
                            {
                                raised = !ImageLimits.IsWorkspaceLimit(error);
                            }
                            Assert(
                                raised && first.Canvas.RenderFailure == null,
                                "손상 예외를 메모리 부족으로 숨겼습니다."
                            );
                        }
                        finally
                        {
                            typeof(Raster).GetProperty("Data").SetValue(image, original);
                        }
                    }
                    finally
                    {
                        foreach (EditorWindow window in new[] { first, second })
                        {
                            window.Canvas.ClearCache();
                            foreach (TabEntry entry in window.Entries)
                                entry.Document?.Release();
                            window.Entries.Clear();
                        }
                    }
                }
            );
            r.Check(
                "async-project-worker-failure-and-post-admission-cancel-release-reservation",
                delegate
                {
                    Page page = new Page(new Raster(2000, 2000));
                    long original = Document.ExternalRetainedBytes;
                    Document.ExternalRetainedBytes += page.MemoryBytes;
                    try
                    {
                        long baseline = Document.WorkspaceBytes;
                        Reject(() =>
                            PageStore
                                .SaveHeldProjectAsync(
                                    page,
                                    Path.Combine(scratch, "nonexistent-parent", "page.pickcanvas")
                                )
                                .GetAwaiter()
                                .GetResult()
                        );
                        Assert(Document.WorkspaceBytes == baseline, "worker I/O 실패 뒤 예약 누수");
                        using (CancellationTokenSource cancellation = new CancellationTokenSource())
                        {
                            string path = Path.Combine(scratch, "post-admission-cancel.pickcanvas");
                            Task task = PageStore.SaveHeldProjectAsync(page, path, cancellation.Token);
                            cancellation.Cancel();
                            try
                            {
                                task.GetAwaiter().GetResult();
                            }
                            catch (OperationCanceledException) { }
                            Assert(
                                Document.WorkspaceBytes == baseline
                                    && Directory.GetFiles(scratch, ".pickcanvas-*.tmp").Length == 0,
                                "입장 후 취소/완료의 예약·임시파일 누수"
                            );
                        }
                    }
                    finally
                    {
                        Document.ExternalRetainedBytes = original;
                    }
                }
            );
            r.Check(
                "memory-admission-refuses-large-clone-before-allocation",
                delegate
                {
                    Reject(
                        delegate
                        {
                            ImageLimits.Reserve(5 * ImageLimits.MaxRasterBytes);
                        }
                    );
                    Assert(
                        Document.WorkspaceBytes <= ImageLimits.MaxWorkspaceBytes,
                        "전체 논리 작업 메모리 한도를 초과했습니다."
                    );
                }
            );
            r.Check(
                "aggregate-raster-limit-counts-shared-independent-originals",
                delegate
                {
                    Raster shared = new Raster(2048, 2048);
                    Page p = new Page(new Raster(1, 1));
                    for (int i = 0; i < 7; i++)
                        p.Elements.Add(new Element { Kind = "image", Raster = shared });
                    p.Validate();
                    p.Elements.Add(new Element { Kind = "image", Raster = shared });
                    Reject(p.Validate);
                    string path = Path.Combine(scratch, "aggregate.pickcanvas");
                    PageStore.SaveProject(RichPage(), path);
                    byte[] before = File.ReadAllBytes(path);
                    Reject(
                        delegate
                        {
                            PageStore.SaveProject(p, path);
                        }
                    );
                    Assert(
                        before.SequenceEqual(File.ReadAllBytes(path)),
                        "문서 합계 초과 저장이 기존 파일을 변경했습니다."
                    );
                }
            );
            r.Check(
                "unknown-date-escaped-string-precision-and-duplicate-key",
                delegate
                {
                    string source = Json.Serializer().Serialize(Json.WritePage(new Page(Asymmetric())));
                    source =
                        "{\"dateString\":\"\\/Date(0)\\/\",\"escaped\":\"quote\\\" slash\\\\ tab\\t 한글 😃\",\"tiny\":1e-100,\"precise\":1234567890123456789012345678901234567890,"
                        + source.Substring(1);
                    string path = Path.Combine(scratch, "unknown.pickcanvas");
                    File.WriteAllText(path, source, new UTF8Encoding(false));
                    Page p = PageStore.Load(path);
                    Assert(
                        p.Extra["dateString"] is string && (string)p.Extra["dateString"] == "/Date(0)/",
                        "날짜처럼 생긴 추가 문자열이 변환됐습니다."
                    );
                    PageStore.SaveProject(p, path);
                    string saved = File.ReadAllText(path);
                    Assert(
                        saved.Contains("1e-100") && saved.Contains("1234567890123456789012345678901234567890"),
                        "추가 숫자 정밀도가 손실됐습니다."
                    );
                    Assert(p.Same(PageStore.Load(path)), "추가 JSON 문자열/숫자 왕복이 다릅니다.");
                    File.WriteAllText(path, "{\"base\":{},\"base\":{},\"elements\":[]}");
                    Reject(
                        delegate
                        {
                            PageStore.Load(path);
                        }
                    );
                    foreach (
                        string malformed in new string[]
                        {
                            "{\"x\":01}",
                            "{\"x\":1.}",
                            "{\"x\":1e}",
                            "{\"x\":true,}",
                            "[1,]",
                            "{\"x\":\"\\q\"}",
                            "{\"x\":\"\\uD800\"}",
                        }
                    )
                        Reject(
                            delegate
                            {
                                Json.Parse(malformed);
                            }
                        );
                }
            );
            r.Check(
                "stream-data-first-raster-order-and-unknown-data-string",
                delegate
                {
                    Page original = RichPage();
                    original.Extra["unknownObject"] = new Dictionary<string, object>
                    {
                        { "data", "not base64 at all" },
                        {
                            "raster",
                            new Dictionary<string, object> { { "data", "also ordinary" } }
                        },
                    };
                    Dictionary<string, object> map = Json.WritePage(original),
                        first = (Dictionary<string, object>)((List<object>)map["elements"])[0],
                        image = (Dictionary<string, object>)first["raster"],
                        raster = (Dictionary<string, object>)map["base"];
                    first["raster"] = new Dictionary<string, object>
                    {
                        { "data", image["data"] },
                        { "h", image["h"] },
                        { "w", image["w"] },
                        { "original", true },
                    };
                    map["base"] = new Dictionary<string, object>
                    {
                        { "data", raster["data"] },
                        { "pixelOrder", "fixture" },
                        { "h", raster["h"] },
                        { "w", raster["w"] },
                    };
                    Dictionary<string, object> order = new Dictionary<string, object>
                    {
                        { "elements", map["elements"] },
                        { "selection", map["selection"] },
                        { "selected", map["selected"] },
                        { "future", map["future"] },
                        { "unknownObject", map["unknownObject"] },
                        { "base", map["base"] },
                    };
                    string path = Path.Combine(scratch, "data-first.pickcanvas");
                    File.WriteAllText(
                        path,
                        Json.Serializer().Serialize(order).Replace("/", "\\/"),
                        new UTF8Encoding(false)
                    );
                    Assert(
                        PageStore.Load(path).Same(original),
                        "data-first/요소먼저/unknown data 문자열이 달라졌습니다."
                    );
                    Page large = new Page(new Raster(127, 97));
                    PageStore.SaveProject(large, path);
                    Assert(PageStore.Load(path).Same(large), "StreamReader 버퍼 경계 픽셀이 다릅니다.");
                }
            );
            r.Check(
                "project-cancellation-preserves-source-target-and-dirty",
                delegate
                {
                    string path = Path.Combine(scratch, "cancel.pickcanvas");
                    PageStore.SaveProject(RichPage(), path);
                    byte[] before = File.ReadAllBytes(path);
                    CancellationTokenSource cancellation = new CancellationTokenSource();
                    cancellation.Cancel();
                    bool canceled = false;
                    try
                    {
                        PageStore.Load(path, cancellation.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        canceled = true;
                    }
                    Assert(
                        canceled && before.SequenceEqual(File.ReadAllBytes(path)),
                        "취소된 읽기가 실행되거나 원본을 변경했습니다."
                    );
                    canceled = false;
                    try
                    {
                        PageStore.SaveProject(RichPage(), path, cancellation.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        canceled = true;
                    }
                    Assert(canceled, "취소된 저장을 실행했습니다.");
                    CancellationTokenSource during = new CancellationTokenSource();
                    canceled = false;
                    try
                    {
                        PageStore.AtomicWrite(
                            path,
                            delegate(Stream stream)
                            {
                                stream.WriteByte(42);
                                during.Cancel();
                            },
                            during.Token
                        );
                    }
                    catch (OperationCanceledException)
                    {
                        canceled = true;
                    }
                    Assert(
                        canceled
                            && before.SequenceEqual(File.ReadAllBytes(path))
                            && Directory.GetFiles(scratch, ".pickcanvas-*.tmp").Length == 0,
                        "저장 중 취소가 기존 파일 또는 임시 정리를 훼손했습니다."
                    );
                }
            );
            r.Check(
                "async-project-snapshot-live-edit-validation-cancel-and-failure",
                delegate
                {
                    string path = Path.Combine(scratch, "async.pickcanvas");
                    long retained = Document.ExternalRetainedBytes;
                    using (Document d = new Document("async", RichPage()))
                    {
                        Page snapshot = d.Page.Clone();
                        Document.ExternalRetainedBytes = retained + snapshot.MemoryBytes;
                        try
                        {
                            var saving = PageStore.SaveProjectAsync(snapshot, path);
                            d.Change(p => p.Base.Data[0] = 19);
                            saving.GetAwaiter().GetResult();
                            d.MarkSaved(snapshot);
                            Assert(
                                PageStore.Load(path).Same(snapshot) && d.Dirty && d.Page.Base.Data[0] == 19,
                                "비동기 저장이 고정 스냅샷/이후 편집/Dirty를 손실했습니다."
                            );
                            byte[] before = File.ReadAllBytes(path);
                            Page invalid = snapshot.Clone();
                            invalid.Selected = Guid.NewGuid();
                            bool returned = false;
                            Reject(
                                delegate
                                {
                                    PageStore.SaveProjectAsync(invalid, path);
                                    returned = true;
                                }
                            );
                            Assert(!returned, "비동기 저장의 페이지 검증이 호출 스레드에서 실행되지 않았습니다.");
                            CancellationTokenSource cancel = new CancellationTokenSource();
                            cancel.Cancel();
                            bool canceled = false;
                            try
                            {
                                PageStore.SaveProjectAsync(snapshot, path, cancel.Token).GetAwaiter().GetResult();
                            }
                            catch (OperationCanceledException)
                            {
                                canceled = true;
                            }
                            Assert(
                                canceled && before.SequenceEqual(File.ReadAllBytes(path)) && d.Dirty,
                                "비동기 저장 취소가 기존 파일/Dirty를 훼손했습니다."
                            );
                            Reject(
                                delegate
                                {
                                    PageStore
                                        .SaveProjectAsync(
                                            snapshot,
                                            Path.Combine(scratch, "async-missing", "file.pickcanvas")
                                        )
                                        .GetAwaiter()
                                        .GetResult();
                                }
                            );
                            Assert(
                                before.SequenceEqual(File.ReadAllBytes(path)) && d.Dirty,
                                "비동기 저장 실패가 기존 파일/Dirty를 훼손했습니다."
                            );
                        }
                        finally
                        {
                            Document.ExternalRetainedBytes = retained;
                        }
                    }
                }
            );
            r.Check(
                "closed-document-release-retains-content-unregisters-budget",
                delegate
                {
                    Document d = new Document("closed", RichPage());
                    d.Change(p => p.Base.Data[0] = 8);
                    Page before = d.Page.Clone();
                    long registered = Document.WorkspaceBytes,
                        retained = d.RetainedBytes;
                    d.Release();
                    Assert(
                        Document.WorkspaceBytes <= registered - retained && d.Page.Same(before) && d.CanUndo,
                        "명시 해제가 메모리 등록 또는 닫은 내용 보존과 다릅니다."
                    );
                    d.Dispose();
                }
            );
            r.Check(
                "global-history-256mib-trims-across-tabs",
                delegate
                {
                    List<Document> docs = new List<Document>();
                    try
                    {
                        for (int tab = 0; tab < 2; tab++)
                        {
                            Document d = new Document("global-history", new Raster(1024, 1024));
                            docs.Add(d);
                            for (int i = 0; i < 36; i++)
                            {
                                byte value = (byte)i;
                                d.Change(p => p.Base.Data[0] = value);
                            }
                        }
                        Assert(
                            Document.WorkspaceHistoryBytes <= ImageLimits.MaxHistoryBytes
                                && Document.WorkspaceBytes <= ImageLimits.MaxWorkspaceBytes,
                            "전체 문서 이력/작업 한도를 초과했습니다."
                        );
                        Assert(docs.Sum(d => d.UndoCount) < 72, "전체 이력 압력에서 다른 탭 이력이 줄지 않았습니다.");
                        Assert(docs.All(d => d.Page.Base.Data[0] == 35), "이력 정리가 현재 픽셀을 변경했습니다.");
                    }
                    finally
                    {
                        foreach (Document d in docs)
                            d.Release();
                    }
                }
            );
            r.Check(
                "external-retained-budget-admission-is-transactional",
                delegate
                {
                    long original = Document.ExternalRetainedBytes;
                    try
                    {
                        Document.ExternalRetainedBytes = original + 4096;
                        Assert(
                            Document.WorkspaceBytes >= original + 4096,
                            "외부 스냅샷 메모리가 전체 합계에서 빠졌습니다."
                        );
                        Reject(
                            delegate
                            {
                                Document.ExternalRetainedBytes = ImageLimits.MaxWorkspaceBytes + 1;
                            }
                        );
                        Assert(
                            Document.ExternalRetainedBytes == original + 4096,
                            "실패한 외부 메모리 등록이 적용됐습니다."
                        );
                    }
                    finally
                    {
                        Document.ExternalRetainedBytes = original;
                    }
                }
            );
            r.Check(
                "nested-edit-buffer-reservation-refuses-before-mask-allocation",
                delegate
                {
                    long original = Document.ExternalRetainedBytes;
                    Document d = new Document("pressure", new Raster(1024, 1024));
                    byte first = d.Page.Base.Data[0];
                    try
                    {
                        Document.ExternalRetainedBytes =
                            original
                            + ImageLimits.MaxWorkspaceBytes
                            - Document.WorkspaceBytes
                            - d.Page.MemoryBytes
                            - 512 * 1024;
                        Reject(
                            delegate
                            {
                                d.Change(p =>
                                    p.Base.Highlight(
                                        new List<Point> { new Point(0, 0), new Point(1000, 1000) },
                                        new Ink(0, 0, 0),
                                        32
                                    )
                                );
                            }
                        );
                        Assert(
                            d.Page.Base.Data[0] == first && !d.CanUndo,
                            "스냅샷+마스크 입장 거절이 현재 문서를 변경했습니다."
                        );
                    }
                    finally
                    {
                        Document.ExternalRetainedBytes = original;
                        d.Release();
                    }
                }
            );
            r.Check(
                "stream-writer-exact-300mib-boundary-before-write",
                delegate
                {
                    string path = Path.Combine(scratch, "stream-boundary.tmp");
                    using (FileStream stream = File.Create(path))
                    {
                        stream.SetLength(ImageLimits.MaxProjectFileBytes - 1);
                        stream.Position = stream.Length;
                        PageStore.CappedWriteStream capped = new PageStore.CappedWriteStream(stream);
                        capped.Write(new byte[] { 1 }, 0, 1);
                        Assert(stream.Length == ImageLimits.MaxProjectFileBytes, "정확한 300 MiB 한계가 거절됐습니다.");
                        Reject(
                            delegate
                            {
                                capped.Write(new byte[] { 2 }, 0, 1);
                            }
                        );
                        Assert(
                            stream.Length == ImageLimits.MaxProjectFileBytes,
                            "한계 초과 데이터가 먼저 기록됐습니다."
                        );
                    }
                    File.Delete(path);
                }
            );
            r.Check(
                "5k-streamed-project-save-edit-load-pixel-hash",
                delegate
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    long memoryBefore = GC.GetTotalMemory(false);
                    string path = Path.Combine(scratch, "5k.pickcanvas"),
                        expected;
                    Stopwatch watch = Stopwatch.StartNew();
                    using (Document d = new Document("5K fixture", new Raster(5120, 2880)))
                    {
                        d.Change(p =>
                        {
                            p.Base.Stamp(Asymmetric(), 0, 0);
                            p.Base.Stamp(Asymmetric(), 5118, 2877);
                            p.Base.Data[(1440 * 5120 + 2560) * 4] = 17;
                        });
                        expected = Hash(d.Page.Base.Data);
                        d.SaveProject(path);
                        Assert(!d.Dirty, "5K 저장 성공 후 Dirty가 남았습니다.");
                    }
                    long saveMs = watch.ElapsedMilliseconds,
                        bytes = new FileInfo(path).Length;
                    watch.Restart();
                    Page loaded = PageStore.Load(path);
                    long loadMs = watch.ElapsedMilliseconds;
                    Assert(
                        loaded.W == 5120 && loaded.H == 2880 && Hash(loaded.Base.Data) == expected,
                        "5K 저장/재로드의 픽셀 해시가 다릅니다."
                    );
                    measurements["5k"] = new Dictionary<string, object>
                    {
                        { "width", 5120 },
                        { "height", 2880 },
                        { "rasterBytes", 5120L * 2880 * 4 },
                        { "projectBytes", bytes },
                        { "saveElapsedMs", saveMs },
                        { "loadElapsedMs", loadMs },
                        { "managedBytesBefore", memoryBefore },
                        { "managedBytesAfter", GC.GetTotalMemory(false) },
                        { "processLifetimePeakWorkingSetBytes", Process.GetCurrentProcess().PeakWorkingSet64 },
                        { "pixelSHA256", expected },
                        {
                            "scope",
                            "단일 프로세스 자체 5K fixture; 편집1회+project 저장+문서 등록해제+project 재로드; cold start/물리 peak 보장/다른 구현 비교 아님"
                        },
                    };
                    File.Delete(path);
                }
            );
            int failed = r.Checks.Count(c => (string)c["status"] == "fail");
            Dictionary<string, object> report = new Dictionary<string, object>
            {
                { "suite", "PickCanvas CrossPlatform core" },
                { "createdUtc", DateTime.UtcNow.ToString("o") },
                { "passed", r.Checks.Count(c => (string)c["status"] == "pass") },
                { "failed", failed },
                { "notRun", r.Checks.Count(c => (string)c["status"] == "not-run") },
                { "elapsedMs", total.ElapsedMilliseconds },
                { "runtimePlatform", RuntimeInformation.OSDescription },
                { "framework", RuntimeInformation.FrameworkDescription },
                { "scope", "자체 fixture 파일과 in-process Avalonia/Skia; 창/클립보드/화면 캡처 없음" },
                { "checks", r.Checks },
                { "measurements", measurements },
                { "assemblySHA256", Hash(File.ReadAllBytes(typeof(CoreValidation).Assembly.Location)) },
                {
                    "limits",
                    new Dictionary<string, object>
                    {
                        { "maxDimension", ImageLimits.MaxDimension },
                        { "maxPageBytes", ImageLimits.MaxPageBytes },
                        { "maxProjectFileBytes", ImageLimits.MaxProjectFileBytes },
                        { "maxWorkspaceBytes", ImageLimits.MaxWorkspaceBytes },
                        { "maxHistoryBytes", ImageLimits.MaxHistoryBytes },
                        { "maxHistorySteps", ImageLimits.MaxHistorySteps },
                    }
                },
                {
                    "limitations",
                    new string[]
                    {
                        "Mac 프로그램에서 Windows 저장 결과를 실제 재개방하는 OS 간 검증은 미확인입니다.",
                        "Avalonia와 AppKit의 글꼴·안티앨리어싱 픽셀 일치는 약속하지 않습니다.",
                        "PNG 반투명 변환은 unpremultiply/re-premultiply 반올림으로 채널 1단계 차이가 허용됩니다; 프로젝트 RGBA는 바이트 단위로 보존됩니다.",
                        "300 MiB는 파일의 절대 상한이며, 논리 메모리 예약 때문에 더 작은 파일도 거절할 수 있습니다.",
                        "512 MiB 논리 합은 실제 프로세스 peak/GC 회수/물리 RAM 상한이 아닙니다.",
                        "실제 GUI/한글 IME 입력/단계별 정밀 peak/현대 .NET 또는 C++ 동일 기능 비교는 이 검증 범위 밖입니다.",
                    }
                },
            };
            string json = Json.Serializer().Serialize(report);
            PageStore.AtomicWrite(
                Path.Combine(destination, "core-validation.json"),
                delegate(Stream stream)
                {
                    byte[] bytes = new UTF8Encoding(false).GetBytes(json);
                    stream.Write(bytes, 0, bytes.Length);
                }
            );
            return failed == 0 ? 0 : 1;
        }
    }
}
