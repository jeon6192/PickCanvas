using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace PickCanvas
{
    // 기본 글꼴·텍스트 글꼴·캡처 라벨 글꼴이 같이 쓰는 선택기다. 누르면 곧바로 전체 목록이 열리고 검색·키보드 선택을 지원한다.
    public sealed class FontPicker : Button
    {
        sealed class Item
        {
            public string Name,
                Display;
        }

        readonly Flyout flyout = new Flyout
        {
            Placement = PlacementMode.BottomEdgeAlignedLeft,
            ShowMode = FlyoutShowMode.Standard,
        };
        readonly TextBox search = new TextBox { MinHeight = Skin.ControlHeight, Height = Skin.ControlHeight };
        readonly ListBox list = new ListBox
        {
            Background = Brushes.Transparent,
            MaxHeight = 300,
            MinHeight = 120,
        };
        readonly TextBlock label = Skin.TextBlock("", 12);
        string value = FontCatalog.DefaultName;
        string[] installed;
        bool silent;

        // 사용자가 목록에서 고르거나 이름을 확정했을 때만 발생한다. Value 설정은 발생시키지 않는다.
        public event Action<string> Changed;
        protected override Type StyleKeyOverride => typeof(Button);

        public static FontPicker Create(string current, Action<string> changed, double width = 190)
        {
            FontPicker picker = new FontPicker();
            picker.Width = width;
            picker.Value = current;
            if (changed != null)
                picker.Changed += changed;
            return picker;
        }

        public FontPicker()
        {
            Height = Skin.ControlHeight;
            MinHeight = Skin.ControlHeight;
            Padding = new Thickness(10, 0, 6, 0);
            Margin = new Thickness(0);
            CornerRadius = new CornerRadius(Skin.ControlRadius);
            BorderThickness = new Thickness(1);
            BorderBrush = Skin.Edge;
            Background = Skin.Surface(false);
            Foreground = Skin.Text;
            VerticalAlignment = VerticalAlignment.Center;
            HorizontalContentAlignment = HorizontalAlignment.Stretch;
            VerticalContentAlignment = VerticalAlignment.Center;
            Grid content = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            content.Children.Add(label);
            Control arrow = UiIcons.Create("more", Skin.Muted, 16);
            arrow.Margin = new Thickness(6, 0, 0, 0);
            arrow.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(arrow, 1);
            content.Children.Add(arrow);
            Content = content;
            Skin.Label(this, "글꼴 선택");
            Skin.Id(this, "font-picker");
            Skin.Label(search, "글꼴 검색");
            Skin.Id(search, "font-search");
            Skin.Id(list, "font-list");
            list.ItemTemplate = new FuncDataTemplate<Item>(
                (item, _) =>
                {
                    TextBlock name = Skin.TextBlock(item.Display, 12);
                    name.TextTrimming = TextTrimming.CharacterEllipsis;
                    return name;
                },
                true
            );
            StackPanel panel = new StackPanel
            {
                Spacing = 6,
                Width = 280,
                Margin = new Thickness(2),
            };
            panel.Children.Add(search);
            panel.Children.Add(list);
            flyout.Content = panel;
            Click += delegate
            {
                OpenList();
            };
            flyout.Opened += delegate
            {
                search.Focus();
                search.SelectAll();
            };
            search.TextChanged += delegate
            {
                if (!silent)
                    Rebuild(search.Text);
            };
            search.KeyDown += SearchKey;
            list.KeyDown += ListKey;
            list.PointerReleased += (_, e) =>
            {
                if (
                    e.InitialPressMouseButton == MouseButton.Left
                    && list.SelectedItem is Item item
                    && IsOverItem(e.Source)
                )
                {
                    Commit(item.Name);
                    e.Handled = true;
                }
            };
        }

        static bool IsOverItem(object source) =>
            source is Visual visual && (visual is ListBoxItem || visual.FindAncestorOfTypeSafe<ListBoxItem>() != null);

        // 현재 값. 설치되지 않은 글꼴 이름도 그대로 가지고 있다.
        public string Value
        {
            get { return value; }
            set
            {
                this.value = String.IsNullOrWhiteSpace(value) ? FontCatalog.DefaultName : value;
                label.Text = this.value;
                label.FontFamily = FontCatalog.Resolve(this.value);
                if (flyout.IsOpen)
                    Rebuild(search.Text);
            }
        }
        public bool IsListOpen
        {
            get { return flyout.IsOpen; }
        }
        public int ItemCount
        {
            get { return list.ItemsSource is IList<Item> items ? items.Count : 0; }
        }
        public IReadOnlyList<string> ItemNames
        {
            get
            {
                return list.ItemsSource is IEnumerable<Item> items
                    ? items.Select(x => x.Name).ToArray()
                    : new string[0];
            }
        }

        public void OpenList()
        {
            installed = FontCatalog.Names().ToArray();
            silent = true;
            search.Text = "";
            silent = false;
            Rebuild("");
            flyout.ShowAt(this);
        }

        public void CloseList()
        {
            flyout.Hide();
        }

        public void Search(string text)
        {
            if (installed == null)
                installed = FontCatalog.Names().ToArray();
            silent = true;
            search.Text = text;
            silent = false;
            Rebuild(text);
        }

        // 목록에 없는 이름도 현재 이름이면 목록 맨 위에 '(설치 안 됨)'으로 남겨 보존한다.
        void Rebuild(string query)
        {
            if (installed == null)
                installed = FontCatalog.Names().ToArray();
            List<Item> items = new List<Item>();
            string q = (query ?? "").Trim();
            bool missing = !installed.Any(x => String.Equals(x, value, StringComparison.OrdinalIgnoreCase));
            if (missing && (q.Length == 0 || value.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0))
                items.Add(new Item { Name = value, Display = value + " (설치 안 됨 · 이름 유지)" });
            foreach (string name in installed)
                if (q.Length == 0 || name.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0)
                    items.Add(new Item { Name = name, Display = name });
            list.ItemsSource = items;
            Item selected = items.FirstOrDefault(x => String.Equals(x.Name, value, StringComparison.OrdinalIgnoreCase));
            list.SelectedItem = selected ?? (q.Length > 0 ? items.FirstOrDefault() : null);
            if (list.SelectedItem != null)
                list.ScrollIntoView(list.SelectedItem);
        }

        void SearchKey(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Down || e.Key == Key.Up)
            {
                int count = ItemCount;
                if (count == 0)
                    return;
                int index = Math.Max(0, list.SelectedIndex) + (e.Key == Key.Down ? 1 : -1);
                if (list.SelectedIndex < 0)
                    index = 0;
                index = Math.Clamp(index, 0, count - 1);
                list.SelectedIndex = index;
                list.ScrollIntoView(list.SelectedItem);
                e.Handled = true;
            }
            else if (e.Key == Key.Enter)
            {
                if (list.SelectedItem is Item item)
                    Commit(item.Name);
                else if (!String.IsNullOrWhiteSpace(search.Text))
                    Commit(search.Text.Trim());
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                flyout.Hide();
                e.Handled = true;
            }
        }

        void ListKey(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && list.SelectedItem is Item item)
            {
                Commit(item.Name);
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                flyout.Hide();
                e.Handled = true;
            }
        }

        // 목록에서 고른 이름만 확정한다. 검색창에서 직접 친 이름은 설치 여부와 상관없이 그대로 보존한다.
        public void Commit(string name)
        {
            if (String.IsNullOrWhiteSpace(name))
                return;
            name = name.Trim();
            flyout.Hide();
            bool changed = !String.Equals(name, value, StringComparison.Ordinal);
            Value = name;
            if (changed)
                Changed?.Invoke(name);
        }
    }

    static class VisualExtras
    {
        internal static T FindAncestorOfTypeSafe<T>(this Avalonia.Visual visual)
            where T : class
        {
            for (
                Avalonia.Visual current = Avalonia.VisualTree.VisualExtensions.GetVisualParent(visual);
                current != null;
                current = Avalonia.VisualTree.VisualExtensions.GetVisualParent(current)
            )
                if (current is T found)
                    return found;
            return null;
        }
    }
}
