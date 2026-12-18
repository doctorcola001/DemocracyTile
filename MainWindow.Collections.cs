using System.Windows;
using System.Windows.Controls;
using DemocracyCT.Models;
using DemocracyCT.Services;

namespace DemocracyCT;

public partial class MainWindow
{
    private StratagemItemViewModel? _activeGroup;
    private IEnumerable<StratagemItemViewModel> Members(string? id) => _items.Where(i => i.GroupId == id);

    private IEnumerable<StratagemItemViewModel> VisibleCards()
    {
        if (_activeGroup != null) yield return _activeGroup;
        foreach (var card in Members(_activeGroup?.Id))
        {
            if (_isCtrlActive && (_armedStratagem != null
                ? card != _armedStratagem
                : _inputBuffer.Count > 0 && (card.IsOnCooldown || !MatchesPrefix(card.Sequence, _inputBuffer)))) continue;
            yield return card;
            if (card.IsGroup && card.Expanded)
                foreach (var child in Members(card.Id)) yield return child;
        }
    }

    private void RefreshCards()
    {
        foreach (var group in _items.Where(i => i.IsGroup)) group.MemberCount = Members(group.Id).Count();
        StratagemList.ItemsSource = VisibleCards().ToList();
    }

    private void ExpandGroup_Click(object sender, RoutedEventArgs e)
    {
        var group = (StratagemItemViewModel)((FrameworkElement)sender).DataContext;
        group.Expanded = !group.Expanded;
        RefreshCards();
        if (group.Expanded && !Members(group.Id).Any()) ShowTemporaryBanner("空合集 · 右键编辑合集与成员", false);
    }

    private void CardMenu_Opened(object sender, RoutedEventArgs e)
    {
        var menu = (ContextMenu)sender;
        if (menu.PlacementTarget is not FrameworkElement { Tag: StratagemItemViewModel card }) return;
        var commands = menu.Items.OfType<MenuItem>().ToArray();
        commands[0].Visibility = card.IsGroup ? Visibility.Visible : Visibility.Collapsed;
        commands[1].Visibility = card.IsGroup ? Visibility.Collapsed : Visibility.Visible;
        commands[^1].Header = card.IsGroup ? "解散合集（保留卡片）" : "从列表移除（保留原文件）";
    }

    private void GroupMembers_Click(object sender, RoutedEventArgs e) => EditGroup((StratagemItemViewModel)((FrameworkElement)sender).DataContext);
    private void NewGroup_Click(object sender, RoutedEventArgs e) => EditGroup(null);
    private void EditGroup_Click(object sender, RoutedEventArgs e) => EditGroup(GetItemFromMenu(sender));

    private void EditGroup(StratagemItemViewModel? existing)
    {
        if (_isCtrlActive || _isEditingSequence) return;
        var group = existing ?? new StratagemItemViewModel(new StratagemRecord
        {
            IsGroup = true, DisplayName = "新合集",
            Sequence = SequenceGenerator.Generate(Members(null).Select(i => i.Sequence))
        }, null);
        _isEditingSequence = true;
        try
        {
            var editor = new CollectionWindow(group, _items) { Owner = this };
            if (editor.ShowDialog() == true) SaveGroup(group, editor.CollectionName, editor.Selected);
        }
        finally { _isEditingSequence = false; }
    }

    private void SaveGroup(StratagemItemViewModel group, string name, HashSet<string>? selected)
    {
        int index = _items.IndexOf(group);
        var previous = Members(group.Id).ToList();
        string oldName = group.DisplayName;
        if (selected == null) _items.Remove(group);
        else if (index < 0) _items.Add(group);
        group.DisplayName = name;
        foreach (var card in previous) card.GroupId = null;
        foreach (var card in _items.Where(i => !i.IsGroup && i.GroupId == null && selected?.Contains(i.Id) == true))
            card.GroupId = group.Id;

        // Codes only need to be unique within the same input stage.
        var conflict = _items.FirstOrDefault(i => SequenceGenerator.HasPrefixConflict(i.Sequence,
            Members(i.GroupId).Where(other => other != i).Select(other => other.Sequence)));
        if (conflict != null || !PersistCurrentRecords())
        {
            if (index < 0) _items.Remove(group);
            else if (selected == null) _items.Insert(index, group);
            group.DisplayName = oldName;
            foreach (var card in Members(group.Id)) card.GroupId = null;
            foreach (var card in previous) card.GroupId = group.Id;
            if (conflict != null) System.Windows.MessageBox.Show(this, $"移动后「{conflict.DisplayName}」与同层指令冲突。请先修改代码再试。", "合集未保存");
            return;
        }
        RefreshLayoutState();
    }
}
