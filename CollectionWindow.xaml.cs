using System.Windows;
using DemocracyCT.Models;
using Card = DemocracyCT.Models.StratagemItemViewModel;

namespace DemocracyCT;

public partial class CollectionWindow : Window
{
    private readonly List<Card> _items;
    private readonly Card _group;
    public string CollectionName => GroupName.Text.Trim();
    public HashSet<string> Selected { get; } = [];

    private sealed record PreviewRow(Card Card, string Name, bool Child, bool Selected, bool Current, string Badge)
    {
        public bool Locked => Child && !Selected;
        public string Code => string.Join("  ", Card.Sequence.Select(d => d switch
        {
            StratagemDirection.Up => "↑", StratagemDirection.Down => "↓",
            StratagemDirection.Left => "←", _ => "→"
        }));
    }

    public CollectionWindow(Card group, IEnumerable<Card> items)
    {
        InitializeComponent();
        _group = group;
        _items = items.ToList();
        Heading.Text = _items.Contains(group) ? "编辑合集" : "新建合集";
        if (!_items.Contains(group)) _items.Add(group);
        Selected.UnionWith(_items.Where(i => i.GroupId == group.Id).Select(i => i.Id));
        GroupName.Text = group.DisplayName;
        GroupName.SelectAll();
        GroupName.Focus();
        GroupName.TextChanged += (_, _) => RefreshPreview();
        RefreshPreview();
        Loaded += (_, _) =>
        {
            int index = Cards.Items.Cast<PreviewRow>().ToList().FindIndex(row => row.Current);
            if (Cards.ItemContainerGenerator.ContainerFromIndex(index) is FrameworkElement row) row.BringIntoView();
        };
    }

    private void RefreshPreview()
    {
        // Keep the original order within each level, without editing live cards until Save.
        var levels = _items.ToLookup(i => Selected.Contains(i.Id) ? _group.Id : i.GroupId == _group.Id ? null : i.GroupId);
        var rows = new List<PreviewRow>();
        foreach (var root in levels[null])
        {
            bool current = root == _group;
            var children = levels[root.Id];
            string badge = (current ? "正在编辑 · " : "") + $"{children.Count()} 张";
            rows.Add(new(root, current ? CollectionName : root.DisplayName, false, false, current, badge));
            foreach (var child in children)
                rows.Add(new(child, child.DisplayName, true, current, false, ""));
        }
        Cards.ItemsSource = rows;
        MemberCount.Text = $"已选 {Selected.Count} 张";
    }

    private void Membership_Click(object sender, RoutedEventArgs e)
    {
        var row = (PreviewRow)((FrameworkElement)sender).DataContext;
        if (!Selected.Remove(row.Card.Id)) Selected.Add(row.Card.Id);
        RefreshPreview();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (CollectionName.Length == 0 || _items.Any(i => i != _group && i.IsGroup && i.DisplayName == CollectionName))
        {
            Error.Text = "请填写不重复的合集名称。";
            return;
        }
        DialogResult = true;
    }
}
