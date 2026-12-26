using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace PickCanvas
{
    // 창 어디에 놓아도 새 탭으로 열고, 캔버스 오른쪽 절반에 놓으면 현재 캔버스에 이미지로 삽입한다.
    public sealed partial class EditorWindow
    {
        Grid dropArea,
            dropOverlay;
        Border dropOpen,
            dropInsert;

        void InstallFileDrop(Grid area)
        {
            dropArea = area;
            dropOpen = DropZone("new", "새 탭으로 열기", "이미지 · 편집 파일", "drop-open");
            dropInsert = DropZone(
                "insert",
                "현재 캔버스에 삽입",
                "이미지만 삽입하고 편집 파일은 새 탭으로 엽니다",
                "drop-insert"
            );
            dropOverlay = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,*"),
                IsVisible = false,
                IsHitTestVisible = false,
            };
            Skin.Id(dropOverlay, "drop-overlay");
            Border shade = new Border { Background = Skin.Stage, Opacity = .94 };
            Grid.SetColumnSpan(shade, 2);
            dropOverlay.Children.Add(shade);
            dropOpen.Margin = new Thickness(24, 24, 8, 24);
            dropInsert.Margin = new Thickness(8, 24, 24, 24);
            dropOverlay.Children.Add(dropOpen);
            Grid.SetColumn(dropInsert, 1);
            dropOverlay.Children.Add(dropInsert);
            area.Children.Add(dropOverlay);
            DragDrop.SetAllowDrop(this, true);
            DragDrop.AddDragEnterHandler(this, DragFiles);
            DragDrop.AddDragOverHandler(this, DragFiles);
            DragDrop.AddDragLeaveHandler(this, (_, _) => ShowDropTarget(null));
            DragDrop.AddDropHandler(this, DropFiles);
        }

        static Border DropZone(string icon, string title, string detail, string id)
        {
            StackPanel body = new StackPanel
            {
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12),
            };
            body.Children.Add(UiIcons.Create(icon, Skin.Accent, 32));
            foreach (TextBlock line in new[] { Skin.TextBlock(title, 15), Skin.TextBlock(detail, 11, Skin.Muted) })
            {
                line.TextAlignment = TextAlignment.Center;
                line.TextWrapping = TextWrapping.Wrap;
                body.Children.Add(line);
            }
            Border zone = new Border
            {
                CornerRadius = new CornerRadius(Skin.PanelRadius),
                BorderThickness = new Thickness(2),
                Child = body,
            };
            Skin.Id(zone, id);
            return zone;
        }

        // 놓을 수 없으면 null, 새 탭이면 false, 삽입이면 true.
        bool? DropTarget(DragEventArgs e)
        {
            if (
                windowClosed
                || closingFlow
                || ModalDepth > 0
                || Active == null
                || HasPreedit()
                || Canvas.HasGesture
                || panPointer != null
                || !e.DataTransfer.Contains(DataFormat.File)
            )
                return null;
            Point at = e.GetPosition(dropArea);
            return new Rect(dropArea.Bounds.Size).Contains(at) && at.X >= dropArea.Bounds.Width / 2;
        }

        void ShowDropTarget(bool? insert)
        {
            dropOverlay.IsVisible = insert.HasValue;
            if (!insert.HasValue)
                return;
            foreach (var zone in new[] { (dropOpen, !insert.Value), (dropInsert, insert.Value) })
            {
                zone.Item1.Background = Skin.Surface(zone.Item2);
                zone.Item1.BorderBrush = zone.Item2 ? Skin.Accent : Skin.Line;
            }
        }

        void DragFiles(object sender, DragEventArgs e)
        {
            bool? insert = DropTarget(e);
            e.DragEffects = insert.HasValue ? DragDropEffects.Copy : DragDropEffects.None;
            ShowDropTarget(insert);
            e.Handled = true;
        }

        void DropFiles(object sender, DragEventArgs e)
        {
            bool? insert = DropTarget(e);
            ShowDropTarget(null);
            e.Handled = true;
            IStorageItem[] items = insert.HasValue ? e.DataTransfer.TryGetFiles() : null;
            if (items == null || items.Length == 0)
            {
                e.DragEffects = DragDropEffects.None;
                return;
            }
            e.DragEffects = DragDropEffects.Copy;
            var files = items.Select(x => (x.Name, x.TryGetLocalPath())).ToArray();
            RunAsync(() => OpenDropped(files, insert.Value));
        }

        // Finder에서 열도록 넘긴 파일. 창 준비나 대화 상자, 그리는 동작이 끝날 때까지 기다렸다가 새 탭으로 연다.
        readonly List<(string name, string path)> waitingFiles = new List<(string, string)>();
        bool editorReady,
            openingWaiting;

        internal void OpenFromSystem(IEnumerable<(string name, string path)> files)
        {
            waitingFiles.AddRange(files);
            if (waitingFiles.Count == 0 || windowClosed)
                return;
            if (IsVisible)
            {
                if (WindowState == WindowState.Minimized)
                    WindowState = WindowState.Normal;
                Activate();
            }
            if (!openingWaiting)
                RunAsync(OpenWaitingFiles);
        }

        async Task OpenWaitingFiles()
        {
            openingWaiting = true;
            try
            {
                while (
                    !windowClosed
                    && (
                        !editorReady
                        || closingFlow
                        || ModalDepth > 0
                        || HasPreedit()
                        || Canvas.HasGesture
                        || panPointer != null
                    )
                )
                    await Task.Delay(200);
            }
            finally
            {
                openingWaiting = false;
            }
            if (windowClosed)
                return;
            var files = waitingFiles.ToArray();
            waitingFiles.Clear();
            TabEntry shown = null;
            // 이미 연 편집 파일은 같은 내용을 두 탭에서 고치지 않도록 그 탭으로 이동한다.
            var rest = files
                .Where(file =>
                {
                    TabEntry entry =
                        file.path == null
                            ? null
                            : Entries.FirstOrDefault(x =>
                                x.ProjectPath != null
                                && String.Equals(
                                    Path.GetFullPath(x.ProjectPath).Normalize(),
                                    Path.GetFullPath(file.path).Normalize(),
                                    StringComparison.OrdinalIgnoreCase
                                )
                            );
                    shown = entry ?? shown;
                    return entry == null;
                })
                .ToArray();
            if (shown != null)
                Safe(() => Activate(shown));
            if (rest.Length > 0)
                await OpenDropped(rest, false);
        }

        async Task OpenDropped((string name, string path)[] files, bool insert)
        {
            if (!CommitText())
                return;
            Document target = Active.Document;
            List<string> failed = new List<string>();
            int opened = 0,
                inserted = 0;
            bool Matches(string path, FilePickerFileType type) =>
                path != null
                && type.Patterns.Any(x => path.EndsWith(x.Substring(1), StringComparison.OrdinalIgnoreCase));
            ModalDepth++;
            try
            {
                // 편집 파일을 먼저 열면 현재 탭이 바뀌므로 삽입할 이미지를 먼저 처리한다.
                foreach (var file in files.OrderBy(x => insert && Matches(x.path, Images) ? 0 : 1))
                {
                    await Task.Yield();
                    if (windowClosed || closingFlow)
                        return; // 끌어온 앱을 붙잡지 않고 파일 사이에 화면도 갱신한다.
                    try
                    {
                        if (file.path == null)
                            throw new NotSupportedException("로컬 파일만 열 수 있습니다.");
                        if (Directory.Exists(file.path))
                            throw new NotSupportedException("폴더는 열 수 없습니다. 안의 파일을 선택하십시오.");
                        if (!Matches(file.path, SupportedFiles))
                            throw new NotSupportedException("지원하지 않는 형식입니다.");
                        if (insert && Matches(file.path, Images))
                        {
                            if (Active?.Document != target)
                                throw new InvalidOperationException("삽입할 문서가 바뀌어 중단했습니다.");
                            InsertRaster(target, PageStore.LoadImage(file.path));
                            Changed();
                            inserted++;
                        }
                        else
                        {
                            OpenFile(file.path);
                            opened++;
                        }
                    }
                    catch (Exception ex) when (Recoverable(ex) || ex is JsonException)
                    {
                        failed.Add(file.name + ": " + ex.Message);
                    }
                }
                if (inserted > 0)
                    SelectTool("move");
            }
            finally
            {
                ModalDepth--;
            }
            if (failed.Count == 0)
            {
                status.Text = String.Join(
                    " ",
                    new[]
                    {
                        inserted > 0 ? $"이미지 {inserted}개를 삽입했습니다." : null,
                        opened > 0 ? $"파일 {opened}개를 새 탭으로 열었습니다." : null,
                    }.Where(x => x != null)
                );
                return;
            }
            await Message(
                "파일을 열지 못했습니다",
                $"{files.Length}개 중 {failed.Count}개를 열지 못했습니다.\n"
                    + String.Join("\n", failed.Take(5))
                    + (failed.Count > 5 ? $"\n외 {failed.Count - 5}개" : ""),
                new[] { "확인" }
            );
        }
    }
}
