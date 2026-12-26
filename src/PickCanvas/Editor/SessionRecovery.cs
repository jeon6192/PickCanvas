using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;

namespace PickCanvas
{
    // 사용자 로컬 프로필 전용이다. 프로젝트 원본이나 Undo 이력은 쓰지 않는다.
    internal sealed class SessionRecovery : IDisposable
    {
        internal const long DiskLimit = 512L * 1024 * 1024;
        internal readonly string Root,
            DirectoryPath;
        readonly FileStream lease;

        internal SessionRecovery(string profile)
        {
            Root = Path.Combine(profile, "session-recovery");
            Directory.CreateDirectory(Root);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(Root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            DirectoryPath = Path.Combine(Root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(DirectoryPath);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(
                    DirectoryPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                );
            lease = new FileStream(
                Path.Combine(DirectoryPath, "active.lock"),
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None
            );
        }

        internal string PathFor(Guid id) => Path.Combine(DirectoryPath, id.ToString("N") + ".pickcanvas");

        internal async Task Write(Guid id, Page snapshot, CancellationToken cancellation = default)
        {
            // 원자 교체 동안 기존본과 새 임시본을 함께 보유할 공간을 예약한다.
            using FileStream diskLease = new FileStream(
                Path.Combine(Root, "write.lock"),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None
            );
            long estimate = ImageLimits.MaxProjectFileBytes;
            long used = Directory
                .EnumerateFiles(Root, "*", SearchOption.AllDirectories)
                .Sum(x => new FileInfo(x).Length);
            if (used + estimate > DiskLimit)
                throw new IOException(
                    "복구 저장소는 총 512 MiB 중 임시 저장에 최대 300 MiB를 예약합니다. 기존 사용량이 212 MiB를 초과하여 새 저장을 중단했습니다. 기존 복구본은 유지됩니다."
                );
            await PageStore.SaveProjectAsync(snapshot, PathFor(id), cancellation).ConfigureAwait(false);
        }

        internal void Discard(Guid id) => File.Delete(PathFor(id));

        internal List<string> Pending()
        {
            List<string> files = new List<string>();
            foreach (string directory in Directory.GetDirectories(Root))
            {
                if (directory == DirectoryPath)
                    continue;
                try
                {
                    string marker = Path.Combine(directory, "active.lock");
                    bool empty;
                    using (
                        FileStream probe = new FileStream(
                            marker,
                            FileMode.OpenOrCreate,
                            FileAccess.ReadWrite,
                            FileShare.None
                        )
                    )
                    {
                        files.AddRange(Directory.EnumerateFiles(directory, "*.pickcanvas"));
                        empty = Directory.EnumerateFileSystemEntries(directory).All(x => x == marker);
                    }
                    // 비정상 종료로 남은 빈 세션만 지운다. 다른 파일이 하나라도 있으면 보존한다.
                    if (empty)
                    {
                        File.Delete(marker);
                        Directory.Delete(directory);
                    }
                }
                catch (IOException)
                { /* 실행 중인 다른 세션은 건드리지 않는다. */
                }
            }
            return files;
        }

        public void Dispose()
        {
            lease.Dispose();
            if (!Directory.EnumerateFiles(DirectoryPath, "*.pickcanvas").Any())
            {
                File.Delete(Path.Combine(DirectoryPath, "active.lock"));
                Directory.Delete(DirectoryPath);
            }
        }
    }

    public sealed partial class EditorWindow
    {
        SessionRecovery sessionRecovery;
        readonly DispatcherTimer recoveryTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        Task recoveryWrite = Task.CompletedTask;
        bool recoveryReady,
            recoveryBusy;
        readonly HashSet<Guid> recoveryDirty = new HashSet<Guid>(),
            recoveryClosing = new HashSet<Guid>();
        readonly Dictionary<Guid, int> recoveryFailures = new Dictionary<Guid, int>();

        void ScheduleSessionRecovery() => ScheduleSessionRecovery(Active);

        void ScheduleSessionRecovery(TabEntry entry)
        {
            if (!recoveryReady || windowClosed || entry?.Document == null || recoveryClosing.Contains(entry.Id))
                return;
            recoveryDirty.Add(entry.Id);
            recoveryFailures.Remove(entry.Id);
            recoveryTimer.Stop();
            recoveryTimer.Interval = TimeSpan.FromMilliseconds(900);
            recoveryTimer.Start();
        }

        async Task StartSessionRecovery()
        {
            TaskCompletionSource<bool> lifetime = new TaskCompletionSource<bool>();
            pendingSaves.Add(lifetime.Task);
            try
            {
                await InitializeSessionRecovery();
            }
            finally
            {
                pendingSaves.Remove(lifetime.Task);
                lifetime.TrySetResult(true);
            }
        }

        async Task InitializeSessionRecovery()
        {
            try
            {
                sessionRecovery = new SessionRecovery(Profile);
                foreach (string path in sessionRecovery.Pending())
                {
                    int choice = await Message(
                        "미저장 문서 복구",
                        $"저장 시각: {File.GetLastWriteTime(path):yyyy-MM-dd HH:mm:ss}\n이전 실행에서 남은 편집 스냅샷이 있습니다. 원본 파일은 변경하지 않습니다.\n복구 시 새 미저장 탭으로 열립니다. Undo 이력, 입력기 조합 중인 글자와 진행 중 드래그는 포함되지 않습니다.\n최초 저장 전 또는 마지막 0.9초 이내 변경은 남아 있지 않을 수 있습니다.",
                        new[] { "새 탭으로 복구", "이 복구본 폐기", "나중에" }
                    );
                    if (choice == 1)
                    {
                        File.Delete(path);
                        continue;
                    }
                    if (choice != 0)
                        continue;
                    try
                    {
                        await RestoreSessionSnapshot(path);
                    }
                    catch (Exception ex) when (Recoverable(ex))
                    {
                        await Message(
                            "문서 복구 실패",
                            ex.Message
                                + "\n이전 복구본은 유지됩니다. 다음 실행에서 다시 복구하거나 폐기할 수 있습니다.",
                            new[] { "확인" }
                        );
                    }
                }
                recoveryReady = true;
                foreach (TabEntry entry in Entries)
                    if (entry.Document?.Dirty == true)
                        recoveryDirty.Add(entry.Id);
                recoveryTimer.Tick += async (_, __) =>
                {
                    recoveryTimer.Stop();
                    if (recoveryBusy)
                    {
                        recoveryTimer.Start();
                        return;
                    }
                    recoveryWrite = WriteSessionRecovery();
                    await recoveryWrite;
                };
                recoveryTimer.Start();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                status.Text = "편집 복구 저장소를 사용할 수 없습니다. 직접 저장하십시오. " + ex.Message;
            }
        }

        internal async Task<TabEntry> RestoreSessionSnapshot(string path)
        {
            Page page = PageStore.Load(path);
            Document doc = new Document("복구한 이미지", page);
            doc.RequiresInitialSave = true;
            bool added = false;
            long held = 0;
            try
            {
                held = HoldBytes(doc.Page.MemoryBytes);
                await sessionRecovery.Write(doc.Id, doc.Page.Clone());
                AddDocument(doc, null, false);
                added = true;
                File.Delete(path);
                return Entries.Single(x => x.Document == doc);
            }
            finally
            {
                if (held != 0)
                    ReleaseBytes(held);
                if (!added)
                {
                    doc.Release();
                    sessionRecovery.Discard(doc.Id);
                }
            }
        }

        async Task WriteSessionRecovery()
        {
            recoveryBusy = true;
            try
            {
                foreach (Guid id in recoveryDirty.ToArray())
                {
                    if (recoveryFailures.TryGetValue(id, out int failures) && failures > 3)
                        continue;
                    // 포인터/스타일의 live preview와 IME 조합이 끝날 때까지 dirty ID를 유지한다.
                    if (Canvas.HasGesture || HasPreedit() || widthBefore != null || colorFlyout.IsOpen)
                    {
                        recoveryTimer.Start();
                        break;
                    }
                    recoveryDirty.Remove(id);
                    TabEntry entry = Entries.FirstOrDefault(x => x.Id == id);
                    if (entry?.Document == null || recoveryClosing.Contains(id))
                    {
                        recoveryFailures.Remove(id);
                        continue;
                    }
                    bool draft = textDocument == entry.Document && textEditor != null;
                    long held = 0;
                    try
                    {
                        if (!entry.Document.Dirty && !draft)
                        {
                            sessionRecovery.Discard(id);
                            continue;
                        }
                        held = HoldBytes(
                            entry.Document.Page.MemoryBytes * 2
                                + (
                                    draft
                                        ? editingElement.EditingMemory + (textEditor.Text?.Length ?? 0) * 2L + 4096
                                        : 0
                                )
                        );
                        Page snapshot = entry.Document.Page.Clone();
                        if (draft)
                        {
                            Element text = editingElement.Clone();
                            text.Text = textEditor.Text ?? "";
                            FillStyle(text);
                            int index = snapshot.Elements.FindIndex(x => x.Id == text.Id);
                            if (index >= 0)
                                snapshot.Elements[index] = text;
                            else if (!string.IsNullOrWhiteSpace(text.Text))
                                snapshot.Elements.Add(text);
                        }
                        await sessionRecovery.Write(id, snapshot);
                        recoveryFailures.Remove(id);
                        if (
                            entry.Warning?.StartsWith("편집 복구본 저장에 실패했습니다.", StringComparison.Ordinal)
                            == true
                        )
                        {
                            entry.Warning = null;
                            RefreshInfo();
                        }
                    }
                    catch (Exception ex) when (Recoverable(ex))
                    {
                        if (!recoveryClosing.Contains(id) && Entries.Contains(entry))
                        {
                            bool newer = recoveryDirty.Contains(id);
                            recoveryDirty.Add(id);
                            if (!newer)
                            {
                                int count = recoveryFailures.TryGetValue(id, out int current) ? current + 1 : 1;
                                recoveryFailures[id] = count;
                                if (count <= 3)
                                {
                                    TimeSpan delay = TimeSpan.FromMilliseconds(900 * (1 << count));
                                    if (!recoveryTimer.IsEnabled || recoveryTimer.Interval < delay)
                                    {
                                        recoveryTimer.Stop();
                                        recoveryTimer.Interval = delay;
                                        recoveryTimer.Start();
                                    }
                                }
                            }
                            if (
                                entry.Warning?.StartsWith("편집 복구본 저장에 실패했습니다.", StringComparison.Ordinal)
                                != true
                            )
                            {
                                entry.Warning =
                                    "편집 복구본 저장에 실패했습니다. 기존 복구본은 유지됩니다. 직접 저장하십시오. "
                                    + ex.Message;
                                RefreshInfo();
                            }
                        }
                    }
                    finally
                    {
                        if (held != 0)
                            ReleaseBytes(held);
                    }
                }
            }
            finally
            {
                recoveryBusy = false;
            }
        }

        internal async Task DiscardSessionRecovery(IEnumerable<TabEntry> entries)
        {
            TabEntry[] targets = entries.ToArray();
            foreach (TabEntry entry in targets)
            {
                recoveryClosing.Add(entry.Id);
                recoveryDirty.Remove(entry.Id);
                recoveryFailures.Remove(entry.Id);
            }
            try
            {
                await recoveryWrite;
                foreach (TabEntry entry in targets)
                {
                    recoveryDirty.Remove(entry.Id);
                    sessionRecovery?.Discard(entry.Id);
                }
            }
            finally
            {
                foreach (TabEntry entry in targets)
                    recoveryClosing.Remove(entry.Id);
            }
        }

        void StopSessionRecovery()
        {
            recoveryTimer.Stop();
            recoveryReady = false;
            try
            {
                sessionRecovery?.Dispose();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.WriteLine(ex);
            }
        }
    }
}
