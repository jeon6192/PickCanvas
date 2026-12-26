using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace PickCanvas
{
    // 모든 팝업이 같이 쓰는 틀: 본문(줄바꿈·스크롤)과 하단 명령줄을 분리해서 본문이 길어져도 버튼이 창 밖으로 밀리지 않는다.
    public sealed partial class EditorWindow
    {
        internal const int MaxCanvasSide = 12000;
        internal const long MaxCanvasPixels = 128L * 1024 * 1024 / 4;
        static string Mod => OperatingSystem.IsMacOS() ? "Command" : "Ctrl";

        partial void HelpCaptureKeys(List<(string keys, string text)> rows);

        static Button DialogButton(string text, string name, string id, Action action, bool primary = false)
        {
            Button b = Skin.Button(text, name, action);
            b.Margin = new Thickness(0);
            b.MinWidth = 88;
            b.Padding = new Thickness(14, 0);
            if (primary)
            {
                b.Background = Skin.Surface(true);
                b.BorderBrush = Skin.Accent;
            }
            Skin.Id(b, id);
            return b;
        }

        // 본문은 ScrollViewer 안에, 명령은 아래 줄에 둔다. 창 높이는 소유 창 안에 들어오게 줄인다.
        Window DialogFrame(string title, double width, double height, Control body, out StackPanel commands)
        {
            Window dialog = Dialog(title, width, Math.Min(height, Math.Max(260, Bounds.Height - 60)));
            commands = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Border bar = new Border
            {
                Height = 60,
                Padding = new Thickness(20, 0),
                BorderBrush = Skin.Line,
                BorderThickness = new Thickness(0, 1, 0, 0),
                Child = commands,
            };
            Skin.Id(bar, "dialog-commands");
            ScrollViewer scroller = new ScrollViewer
            {
                Content = new Border { Padding = new Thickness(20, 18), Child = body },
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            };
            Skin.Id(scroller, "dialog-body");
            Grid.SetRow(bar, 1);
            Grid frame = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
            frame.Children.Add(scroller);
            frame.Children.Add(bar);
            dialog.Content = frame;
            return dialog;
        }

        static double ButtonWidth(string text) => Math.Max(88, text.Length * 13 + 30);

        internal async Task<int> Message(string title, string text, string[] choices)
        {
            double buttons = choices.Sum(x => ButtonWidth(x)) + 8 * (choices.Length - 1) + 40,
                width = Math.Max(440, buttons);
            double lineWidth = width - 40 - 24,
                lines = text.Split('\n').Sum(line => Math.Max(1, Math.Ceiling(line.Length * 13.0 / lineWidth)));
            TextBlock label = Skin.TextBlock(text, 13);
            label.TextWrapping = TextWrapping.Wrap;
            label.VerticalAlignment = VerticalAlignment.Top;
            Skin.Id(label, "dialog-message");
            Window dialog = DialogFrame(
                title,
                width,
                Math.Max(200, lines * 21 + 36 + 60 + 20),
                label,
                out StackPanel commands
            );
            for (int i = 0; i < choices.Length; i++)
            {
                int index = i;
                commands.Children.Add(
                    DialogButton(choices[i], choices[i], "dialog-button-" + i, () => dialog.Close(index), i == 0)
                );
            }
            dialog.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    dialog.Close();
                    e.Handled = true;
                }
            };
            int result = -1;
            ModalDepth++;
            try
            {
                int? value = await dialog.ShowDialog<int?>(this);
                result = value ?? -1;
            }
            finally
            {
                ModalDepth--;
            }
            return result;
        }

        async Task<string> Prompt(string title, string text)
        {
            StackPanel body = new StackPanel { Spacing = 8 };
            body.Children.Add(Skin.TextBlock("이름", 11, Skin.Muted));
            TextBox input = new TextBox { Text = text, MaxLength = 160 };
            Skin.Id(input, "prompt-input");
            body.Children.Add(input);
            Window dialog = DialogFrame(title, 420, 200, body, out StackPanel commands);
            void Accept()
            {
                if (!string.IsNullOrWhiteSpace(input.Text))
                    dialog.Close(input.Text.Trim());
            }
            commands.Children.Add(DialogButton("취소", "취소", "prompt-cancel", () => dialog.Close(null)));
            commands.Children.Add(DialogButton("확인", "확인", "prompt-ok", Accept, true));
            dialog.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    dialog.Close(null);
                    e.Handled = true;
                }
                else if (e.Key == Key.Enter)
                {
                    Accept();
                    e.Handled = true;
                }
            };
            dialog.Opened += delegate
            {
                input.Focus();
                input.SelectAll();
            };
            ModalDepth++;
            try
            {
                return await dialog.ShowDialog<string>(this);
            }
            finally
            {
                ModalDepth--;
            }
        }

        async Task<double?> ExportQuality(bool webp = false)
        {
            StackPanel body = new StackPanel { Spacing = 10 };
            TextBlock label = Skin.TextBlock(
                webp ? "투명 영역을 유지합니다. 100%는 무손실로 저장합니다." : "투명 영역은 흰색으로 저장됩니다.",
                12,
                Skin.Muted
            );
            label.TextWrapping = TextWrapping.Wrap;
            Slider slider = Skin.Slider(10, 100, 90, "jpeg-quality-slider", "이미지 압축 품질");
            slider.TickFrequency = 1;
            slider.IsSnapToTickEnabled = true;
            TextBlock value = Skin.TextBlock("90%", 12);
            value.HorizontalAlignment = HorizontalAlignment.Right;
            Skin.Id(value, "jpeg-quality-value");
            Grid row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,52"), Height = Skin.SliderHeight };
            row.Children.Add(slider);
            Grid.SetColumn(value, 1);
            row.Children.Add(value);
            slider.ValueChanged += delegate
            {
                value.Text = ((int)slider.Value).ToString(CultureInfo.InvariantCulture) + "%";
            };
            body.Children.Add(Skin.TextBlock("품질", 11, Skin.Muted));
            body.Children.Add(row);
            body.Children.Add(label);
            Window dialog = DialogFrame("이미지 저장 품질", 440, 240, body, out StackPanel commands);
            commands.Children.Add(DialogButton("취소", "이미지 저장 취소", "jpeg-cancel", () => dialog.Close(null)));
            commands.Children.Add(
                DialogButton(
                    "저장",
                    "이미지 품질 적용",
                    "jpeg-ok",
                    () => dialog.Close((double?)(slider.Value / 100)),
                    true
                )
            );
            dialog.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    dialog.Close(null);
                    e.Handled = true;
                }
            };
            ModalDepth++;
            try
            {
                return await dialog.ShowDialog<double?>(this);
            }
            finally
            {
                ModalDepth--;
            }
        }

        // ---- 도움말 ----
        static string AppVersion()
        {
            var attribute = typeof(EditorWindow)
                .Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
                .FirstOrDefault();
            string version = attribute?.InformationalVersion ?? "2.0";
            int plus = version.IndexOf('+');
            return plus >= 0 ? version.Substring(0, plus) : version;
        }

        static Control KeyChips(string keys)
        {
            // 한 조합(Ctrl+Shift+Z)은 가로 StackPanel 하나라서 줄바꿈으로 찢어지지 않고, 대안 조합은 다음 줄에 "또는"과 함께 쓴다.
            StackPanel rows = new StackPanel
            {
                Orientation = Orientation.Vertical,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Skin.Id(rows, "help-keys");
            string[] alternatives = keys.Split(new[] { " / " }, StringSplitOptions.None);
            for (int a = 0; a < alternatives.Length; a++)
            {
                StackPanel chord = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 4,
                    Margin = new Thickness(0, 2),
                };
                Skin.Id(chord, "help-chord");
                if (a > 0)
                {
                    TextBlock or = Skin.TextBlock("또는", 11, Skin.Muted);
                    or.Margin = new Thickness(0, 0, 4, 0);
                    chord.Children.Add(or);
                }
                string[] parts = alternatives[a].Split('+');
                for (int p = 0; p < parts.Length; p++)
                {
                    if (p > 0)
                        chord.Children.Add(Skin.TextBlock("+", 11, Skin.Muted));
                    TextBlock key = Skin.TextBlock(parts[p], 11.5);
                    key.FontWeight = FontWeight.SemiBold;
                    chord.Children.Add(
                        new Border
                        {
                            Background = Skin.Card,
                            BorderBrush = Skin.Edge,
                            BorderThickness = new Thickness(1),
                            CornerRadius = new CornerRadius(5),
                            Padding = new Thickness(7, 2),
                            Child = key,
                        }
                    );
                }
                rows.Children.Add(chord);
            }
            return rows;
        }

        static Control HelpRow(string keys, string text)
        {
            Grid row = new Grid { ColumnDefinitions = new ColumnDefinitions("236,*"), MinHeight = 32 };
            Skin.Id(row, "help-row");
            row.Children.Add(KeyChips(keys));
            TextBlock description = Skin.TextBlock(text, 12);
            description.TextWrapping = TextWrapping.Wrap;
            description.Margin = new Thickness(8, 4);
            Grid.SetColumn(description, 1);
            row.Children.Add(description);
            return row;
        }

        static Control HelpSection(string title, IEnumerable<(string keys, string text)> rows)
        {
            StackPanel section = new StackPanel { Spacing = 2, Margin = new Thickness(0, 0, 0, 14) };
            TextBlock header = Skin.TextBlock(title, 11, Skin.Accent);
            header.FontWeight = FontWeight.SemiBold;
            header.Margin = new Thickness(0, 0, 0, 4);
            section.Children.Add(header);
            foreach (var row in rows)
                section.Children.Add(HelpRow(row.keys, row.text));
            return section;
        }

        async Task Help()
        {
            string m = Mod;
            StackPanel body = new StackPanel { Spacing = 0 };
            Skin.Id(body, "help-body");
            TextBlock intro = Skin.TextBlock("PickCanvas " + AppVersion(), 14);
            intro.FontWeight = FontWeight.SemiBold;
            body.Children.Add(intro);
            TextBlock lead = Skin.TextBlock(
                "화면을 캡처하고 그림·글자를 더해 이미지로 저장합니다. 아래는 이 컴퓨터에서 사용하는 키 조합입니다.",
                12,
                Skin.Muted
            );
            lead.TextWrapping = TextWrapping.Wrap;
            lead.Margin = new Thickness(0, 4, 0, 16);
            body.Children.Add(lead);
            body.Children.Add(
                HelpSection(
                    "파일",
                    new[]
                    {
                        (m + "+N", "새 이미지 만들기"),
                        (m + "+O", "이미지 또는 편집 파일 열기"),
                        ("파일 끌어다 놓기", "왼쪽은 새 탭으로 열기, 오른쪽은 현재 캔버스에 삽입"),
                        (m + "+S", "이미지로 저장 (합성 결과)"),
                        (m + "+Shift+S", "편집 파일(.pickcanvas)로 저장"),
                        (m + "+W", "현재 탭 닫기"),
                        (m + "+Shift+T", "닫은 탭 다시 열기"),
                        (m + "+,", "환경설정 열기"),
                    }
                )
            );
            body.Children.Add(
                HelpSection(
                    "문서 탭·화면",
                    new[]
                    {
                        ("Control+Tab / Control+PageDown", "다음 탭 (끝에서 처음으로 순환)"),
                        ("Control+Shift+Tab / Control+PageUp", "이전 탭"),
                        ("Shift+Tab", "캔버스에서 이전 탭"),
                        (m + "+1~8", "번호로 탭 선택"),
                        (m + "+9", "마지막 탭"),
                        (m + "+＋ / " + m + "+−", "확대 / 축소"),
                        (m + "+0", "100% 배율"),
                        ("F1", "사용 안내"),
                    }
                )
            );
            body.Children.Add(
                HelpSection(
                    "도구 (캔버스에서)",
                    new[]
                    {
                        ("V", "이동"),
                        ("M", "픽셀 선택"),
                        ("I", "스포이드"),
                        ("B", "펜"),
                        ("H", "형광펜"),
                        ("E", "지우개"),
                        ("T", "텍스트"),
                        ("L", "직선"),
                        ("R", "사각형"),
                        ("O", "타원"),
                        ("A", "화살표"),
                    }
                )
            );
            body.Children.Add(
                HelpSection(
                    "편집",
                    new[]
                    {
                        (m + "+Z", "실행 취소"),
                        (m + "+Shift+Z / " + m + "+Y", "다시 실행"),
                        (m + "+C", "복사 (픽셀 선택이 있으면 선택 영역만)"),
                        (m + "+V", "현재 캔버스에 붙여넣기"),
                        (m + "+Shift+V", "새 탭으로 붙여넣기"),
                        (m + "+A", "전체 픽셀 선택"),
                        ("Delete", "선택한 요소 삭제, 또는 선택한 픽셀 비우기"),
                        ("방향키", "선택한 요소를 1 px 이동"),
                        ("Shift+방향키", "선택한 요소를 10 px 이동"),
                        ("Ctrl+드래그", "요소 이동 중 정렬 맞춤 해제"),
                        ("Esc", "진행 중인 작업 취소, 선택 해제"),
                    }
                )
            );
            body.Children.Add(
                HelpSection("텍스트", new[] { (m + "+Enter", "입력 중인 텍스트 확정"), ("Esc", "입력 취소") })
            );
            List<(string keys, string text)> capture = new List<(string, string)>();
            HelpCaptureKeys(capture);
            if (capture.Count > 0)
                body.Children.Add(HelpSection("전역 캡처 (현재 설정)", capture));
            else
            {
                TextBlock note = Skin.TextBlock(
                    "전역 캡처 단축키는 환경설정에서 확인하고 바꿀 수 있습니다.",
                    12,
                    Skin.Muted
                );
                note.TextWrapping = TextWrapping.Wrap;
                note.Margin = new Thickness(0, 0, 0, 14);
                body.Children.Add(note);
            }
            TextBlock notes = Skin.TextBlock(
                "캔버스 크기 변경은 재샘플링 없이 자르거나 흰 여백을 추가합니다.\n외부 서버 전송, 분석 수집, 시작 프로그램 등록은 없습니다.",
                12,
                Skin.Muted
            );
            notes.TextWrapping = TextWrapping.Wrap;
            body.Children.Add(notes);
            Window dialog = DialogFrame("PickCanvas 정보 및 사용 안내", 680, 660, body, out StackPanel commands);
            commands.Children.Add(DialogButton("확인", "도움말 닫기", "help-ok", () => dialog.Close(0), true));
            dialog.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape || e.Key == Key.Enter)
                {
                    dialog.Close();
                    e.Handled = true;
                }
            };
            ModalDepth++;
            try
            {
                await dialog.ShowDialog(this);
            }
            finally
            {
                ModalDepth--;
            }
        }

        // ---- 크기 대화상자: 너비·높이를 Slider와 숫자로 같이 조절한다. 미리 계산만 하고, 문서는 적용을 눌러야 한 번 바뀐다. ----
        static string RatioText(int w, int h)
        {
            int a = w,
                b = h;
            while (b != 0)
            {
                int t = a % b;
                a = b;
                b = t;
            }
            int rw = w / a,
                rh = h / a;
            return rw <= 64 && rh <= 64
                ? rw + ":" + rh
                : ((double)w / h).ToString("0.###", CultureInfo.InvariantCulture) + ":1";
        }

        static void FitRatio(ref int w, ref int h, int sourceW, int sourceH, bool driveWidth)
        {
            double aspect = (double)sourceH / sourceW;
            for (int guard = 0; guard < MaxCanvasSide * 2; guard++)
            {
                if (driveWidth)
                    h = Math.Max(1, (int)Math.Round(w * aspect));
                else
                    w = Math.Max(1, (int)Math.Round(h / aspect));
                if (w <= MaxCanvasSide && h <= MaxCanvasSide && (long)w * h <= MaxCanvasPixels)
                    return;
                if (driveWidth)
                {
                    if (w <= 1)
                        return;
                    w--;
                }
                else
                {
                    if (h <= 1)
                        return;
                    h--;
                }
            }
        }

        async Task<int[]> SizeDialog(string title, int width, int height, bool create = false)
        {
            int sourceW = width,
                sourceH = height,
                w = width,
                h = height;
            bool changing = false,
                invalid = false;
            Slider MakeSlider(int value, string id, string name)
            {
                Slider s = Skin.Slider(1, MaxCanvasSide, value, id, name);
                s.SmallChange = 1;
                s.LargeChange = 100;
                s.TickFrequency = 1;
                s.IsSnapToTickEnabled = true;
                return s;
            }
            Slider widthSlider = MakeSlider(w, "size-width-slider", "너비 조절"),
                heightSlider = MakeSlider(h, "size-height-slider", "높이 조절");
            TextBox widthBox = Skin.Field(w.ToString(CultureInfo.InvariantCulture), 84, "너비(px)"),
                heightBox = Skin.Field(h.ToString(CultureInfo.InvariantCulture), 84, "높이(px)");
            Skin.Id(widthBox, "size-width-box");
            Skin.Id(heightBox, "size-height-box");
            Grid DimensionRow(string name, Slider slider, TextBox box)
            {
                Grid row = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("44,*,84,26"),
                    Height = 34,
                    ColumnSpacing = 8,
                };
                TextBlock label = Skin.TextBlock(name, 12);
                row.Children.Add(label);
                Grid.SetColumn(slider, 1);
                row.Children.Add(slider);
                box.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(box, 2);
                row.Children.Add(box);
                TextBlock unit = Skin.TextBlock("px", 11, Skin.Muted);
                Grid.SetColumn(unit, 3);
                row.Children.Add(unit);
                return row;
            }
            CheckBox ratio = new CheckBox { Content = "비율 고정" };
            Skin.Id(ratio, "size-ratio");
            Skin.Label(ratio, "원래 비율 유지");
            TextBlock info = Skin.TextBlock("", 12);
            info.TextWrapping = TextWrapping.Wrap;
            Skin.Id(info, "size-info");
            TextBlock error = Skin.TextBlock("", 11, Skin.Muted);
            error.TextWrapping = TextWrapping.Wrap;
            error.MinHeight = 16;
            Skin.Id(error, "size-error");
            TextBlock limit = Skin.TextBlock(
                "각 변은 1~12,000 px이며 전체 메모리는 128 MiB까지입니다. 넘으면 가까운 값으로 맞춥니다.",
                11,
                Skin.Muted
            );
            limit.TextWrapping = TextWrapping.Wrap;
            StackPanel body = new StackPanel { Spacing = 10 };
            body.Children.Add(DimensionRow("너비", widthSlider, widthBox));
            body.Children.Add(DimensionRow("높이", heightSlider, heightBox));
            body.Children.Add(ratio);
            body.Children.Add(info);
            body.Children.Add(error);
            body.Children.Add(limit);
            Window dialog = DialogFrame(title, 480, create ? 370 : 330, body, out StackPanel commands);
            Button apply = DialogButton(
                    create ? "만들기" : "적용",
                    create ? "새 이미지 만들기" : "크기 적용",
                    "size-apply",
                    () =>
                    {
                        if (!invalid)
                            dialog.Close(new[] { w, h });
                    },
                    true
                ),
                cancel = DialogButton("취소", create ? "새 이미지 취소" : "크기 변경 취소", "size-cancel", () =>
                    dialog.Close(null)
                );
            commands.Children.Add(cancel);
            commands.Children.Add(apply);
            if (create)
            {
                WrapPanel presets = new WrapPanel { ItemSpacing = 6, LineSpacing = 6 };
                Skin.Id(presets, "size-presets");
                foreach (
                    (int presetW, int presetH) in new[]
                    {
                        (640, 480),
                        (1280, 720),
                        (1920, 1080),
                        (1080, 1080),
                        (1080, 1920),
                    }
                )
                {
                    Button preset = Skin.Button(
                        $"{presetW}×{presetH}",
                        $"너비 {presetW}, 높이 {presetH} 픽셀로 맞춤",
                        () =>
                        {
                            invalid = false;
                            sourceW = w = presetW;
                            sourceH = h = presetH;
                            Show();
                        }
                    );
                    preset.Margin = new Thickness(0);
                    preset.Padding = new Thickness(8, 0);
                    preset.Height = 28;
                    preset.MinHeight = 28;
                    Skin.Id(preset, $"size-preset-{presetW}x{presetH}");
                    presets.Children.Add(preset);
                }
                body.Children.Insert(0, presets);
            }
            void Show()
            {
                changing = true;
                widthSlider.Value = w;
                heightSlider.Value = h;
                if (!(widthBox.IsFocused && invalid))
                    widthBox.Text = w.ToString(CultureInfo.InvariantCulture);
                if (!(heightBox.IsFocused && invalid))
                    heightBox.Text = h.ToString(CultureInfo.InvariantCulture);
                changing = false;
                info.Text =
                    (create ? "" : $"현재 {sourceW} × {sourceH} px → ")
                    + $"{(create ? "" : "새 ")}{w} × {h} px · 비율 {RatioText(w, h)} · 메모리 {(double)w * h * 4 / 1048576:0.0} MiB";
                apply.IsEnabled = !invalid;
                if (!invalid)
                    error.Text = "";
            }
            void Change(int value, bool isWidth)
            {
                invalid = false;
                value = Math.Clamp(value, 1, MaxCanvasSide);
                if (isWidth)
                    w = value;
                else
                    h = value;
                if (ratio.IsChecked == true)
                    FitRatio(ref w, ref h, sourceW, sourceH, isWidth);
                else if ((long)w * h > MaxCanvasPixels)
                {
                    if (isWidth)
                        w = (int)Math.Max(1, MaxCanvasPixels / h);
                    else
                        h = (int)Math.Max(1, MaxCanvasPixels / w);
                }
                Show();
            }
            void FromText(TextBox box, bool isWidth)
            {
                if (changing)
                    return;
                if (
                    int.TryParse(
                        (box.Text ?? "").Trim(),
                        NumberStyles.None,
                        CultureInfo.InvariantCulture,
                        out int value
                    )
                    && value >= 1
                    && value <= MaxCanvasSide
                )
                    Change(value, isWidth);
                else
                {
                    invalid = true;
                    error.Text = "1~12,000 사이의 정수를 입력하십시오.";
                    apply.IsEnabled = false;
                }
            }
            widthBox.TextChanged += delegate
            {
                FromText(widthBox, true);
            };
            heightBox.TextChanged += delegate
            {
                FromText(heightBox, false);
            };
            widthBox.LostFocus += delegate
            {
                invalid = false;
                Show();
            };
            heightBox.LostFocus += delegate
            {
                invalid = false;
                Show();
            };
            widthSlider.ValueChanged += delegate
            {
                if (!changing)
                    Change((int)Math.Round(widthSlider.Value), true);
            };
            heightSlider.ValueChanged += delegate
            {
                if (!changing)
                    Change((int)Math.Round(heightSlider.Value), false);
            };
            ratio.IsCheckedChanged += delegate
            {
                if (ratio.IsChecked == true)
                    Change(w, true);
            };
            dialog.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    dialog.Close(null);
                    e.Handled = true;
                }
                else if (e.Key == Key.Enter && !invalid)
                {
                    dialog.Close(new[] { w, h });
                    e.Handled = true;
                }
            };
            Show();
            ModalDepth++;
            try
            {
                return await dialog.ShowDialog<int[]>(this);
            }
            finally
            {
                ModalDepth--;
            }
        }
    }
}
