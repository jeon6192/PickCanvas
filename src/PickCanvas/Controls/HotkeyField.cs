using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace PickCanvas
{
    // 일반 텍스트/클립보드 입력 대신 실제 키 조합을 기록하는 필드다. 설정 저장 전에는 전역 키를 바꾸지 않는다.
    public sealed class HotkeyField : TextBox
    {
        CaptureHotkey value = new CaptureHotkey { Enabled = false },
            before;
        public event Action<bool> RecordingChanged;
        public bool IsRecording { get; private set; }
        public string Hint { get; private set; } = "선택한 후 키 조합을 누르십시오. Esc는 취소, Delete는 해제합니다.";
        public event Action HintChanged;
        protected override Type StyleKeyOverride => typeof(TextBox);
        public CaptureHotkey Value
        {
            get => value.Snapshot();
            set
            {
                this.value = (value ?? new CaptureHotkey { Enabled = false }).Snapshot();
                Text = this.value.ToString();
            }
        }

        public HotkeyField()
        {
            IsReadOnly = true;
            MinHeight = 36;
            Height = 36;
            Padding = new Avalonia.Thickness(10, 5);
            VerticalContentAlignment = VerticalAlignment.Center;
            CaretBrush = Brushes.Transparent;
            Text = value.ToString();
        }

        protected override void OnGotFocus(FocusChangedEventArgs e)
        {
            base.OnGotFocus(e);
            if (IsRecording)
                return;
            before = value.Snapshot();
            IsRecording = true;
            SetHint("키 조합을 누르십시오. Esc는 이전 값으로 돌아갑니다.");
            RecordingChanged?.Invoke(true);
            SelectAll();
        }

        protected override void OnLostFocus(FocusChangedEventArgs e)
        {
            Text = value.ToString();
            if (IsRecording)
            {
                IsRecording = false;
                before = null;
                RecordingChanged?.Invoke(false);
            }
            base.OnLostFocus(e);
        }

        void SetHint(string text)
        {
            Hint = text;
            ToolTip.SetTip(this, text);
            HintChanged?.Invoke();
        }

        public void Disable()
        {
            Value = new CaptureHotkey { Enabled = false };
            SetHint("이 캡처의 전역 단축키를 사용하지 않습니다.");
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.Key == Key.Tab)
            {
                base.OnKeyDown(e);
                return;
            }
            e.Handled = true;
            if (e.Key == Key.Escape)
            {
                if (before != null)
                    Value = before;
                SetHint("입력을 취소했습니다. 이전 키 조합을 유지합니다.");
                return;
            }
            if ((e.Key == Key.Delete || e.Key == Key.Back) && e.KeyModifiers == KeyModifiers.None)
            {
                Disable();
                return;
            }
            string name = e.Key.ToString();
            if (
                name == "LeftCtrl"
                || name == "RightCtrl"
                || name == "LeftAlt"
                || name == "RightAlt"
                || name == "LeftShift"
                || name == "RightShift"
                || name == "LWin"
                || name == "RWin"
            )
            {
                SetHint("보조 키를 누른 채 사용할 문자·숫자·F1~F12 키를 누르십시오.");
                return;
            }
            uint key = 0;
            if (name.Length == 1 && name[0] >= 'A' && name[0] <= 'Z')
                key = name[0];
            else if (name.Length == 2 && name[0] == 'D' && name[1] >= '0' && name[1] <= '9')
                key = name[1];
            else if (
                name.Length == 7
                && name.StartsWith("NumPad", StringComparison.Ordinal)
                && name[6] >= '0'
                && name[6] <= '9'
            )
                key = name[6];
            else if (
                name.StartsWith("F", StringComparison.Ordinal)
                && Int32.TryParse(name.Substring(1), out int function)
                && function >= 1
                && function <= 12
            )
                key = (uint)(0x6F + function);
            uint modifiers = 0;
            if ((e.KeyModifiers & KeyModifiers.Control) != 0)
                modifiers |= HotkeyModifiers.Ctrl;
            if ((e.KeyModifiers & KeyModifiers.Alt) != 0)
                modifiers |= HotkeyModifiers.Alt;
            if ((e.KeyModifiers & KeyModifiers.Shift) != 0)
                modifiers |= HotkeyModifiers.Shift;
            if ((e.KeyModifiers & KeyModifiers.Meta) != 0)
                modifiers |= HotkeyModifiers.Meta;
            if (key == 0 || modifiers == 0)
            {
                SetHint(
                    (OperatingSystem.IsMacOS() ? "Command·Control·Option·Shift" : "Ctrl·Alt·Shift")
                        + " 등의 보조 키와 문자·숫자·F1~F12를 함께 누르십시오."
                );
                return;
            }
            Value = new CaptureHotkey(modifiers, key);
            SetHint("기록됨: " + value + " · 환경설정을 저장하면 적용됩니다.");
            SelectAll();
        }

        protected override void OnKeyUp(KeyEventArgs e)
        {
            if (IsRecording && e.Key != Key.Tab)
            {
                e.Handled = true;
                return;
            }
            base.OnKeyUp(e);
        }
    }
}
