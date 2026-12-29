using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using ZapretUI.Services;

namespace ZapretUI;

public partial class MainWindow
{
    private string[] _customSites = [];
    private string CustomLabel => (UiText.English ? "VPN sites" : "Сайты через VPN") + $" · {_customSites.Length}";

    // Work on a private draft. Changing rows, typing and flipping switches cannot touch an active tunnel.
    private sealed class GroupEdit(VpnSiteGroup source) : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        internal string Name { get; set; } = source.Name;
        internal string Text { get; set; } = string.Join(Environment.NewLine, source.Domains);
        internal int InvalidLine { get; set; }
        internal string[] Domains { get; set; } = source.Domains;
        public bool Enabled { get; set; } = source.Enabled;
        public string Title => string.IsNullOrWhiteSpace(Name) ? (UiText.English ? "Untitled" : "Без названия") : Name.Trim();
        public string ToggleHint => (UiText.English ? "Route via VPN · " : "Направлять через VPN · ") + Title;
        public string Summary => InvalidLine != 0 ? (UiText.English ? "Check domains" : "Проверьте домены")
            : (UiText.English ? $"Domains · {Domains.Length}" : $"Доменов · {Domains.Length}");
        internal VpnSiteGroup Value => new(Name.Trim(), Enabled, Domains);
        internal void Notify() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    private readonly List<GroupEdit> _groupEdits = [];
    private GroupEdit? CurrentGroup => VpnGroupList.SelectedItem as GroupEdit;
    private bool _changingGroup;
    private bool _groupsDirty;
    private (string Text, System.Windows.Media.Brush Brush)? _beforeGroups;
    private string? _groupTip;
    private bool VpnGroupsBusy => NetworkCheckBusy || _aiTask != null || _subscriptionTask != null || ServerSwitchBusy || ServerSpeedBusy || _exiting;

    private void RefreshVpnSiteAction()
    {
        var groups = VpnGroups.Read(_settings);
        VpnSiteAction.Text = groups.Length == 0 ? (UiText.English ? "Add" : "Добавить")
            : (UiText.English ? "Groups" : "Группы") + $" · {groups.Count(g => g.Enabled)}/{groups.Length}";
    }

    private void OpenVpnSites_Click(object sender, RoutedEventArgs e)
    {
        if (!VpnFullMode && !VpnGroupsBusy) ShowAiPage(VpnSitesPage);
    }

    private void PrepareVpnGroups()
    {
        _beforeGroups = _tunnel?.Running == true ? (AiDetail.Text, AiDetail.Foreground) : null;
        GroupHeading.Text = UiText.English ? "Site groups" : "Группы сайтов";
        GroupDescription.Text = UiText.English ? "Turn on the groups to route through the VPN, then save."
            : "Включите нужные группы и сохраните выбор.";
        AddVpnGroup.Content = UiText.English ? "＋  Add group" : "＋  Создать группу";
        DeleteVpnGroup.Content = UiText.English ? "Delete group" : "Удалить группу";
        VpnGroupLabel.Text = UiText.English ? "Group name" : "Название группы";
        VpnGroupEmpty.Text = UiText.English ? "All groups removed. Save to apply, or add a new group."
            : "Группы удалены. Сохраните изменения или создайте новую группу.";
        _groupEdits.Clear();
        _groupEdits.AddRange(VpnGroups.Read(_settings).Select(g => new GroupEdit(g)));
        if (_groupEdits.Count == 0) _groupEdits.Add(NewGroupEdit());
        _groupsDirty = false;
        SelectGroupAt(0);
        VpnSiteInput.Focus();
    }

    private GroupEdit NewGroupEdit() =>
        new(new VpnSiteGroup(VpnGroups.NewName(_groupEdits.Select(g => g.Name), UiText.English), true, []));

    private bool CanLeaveVpnGroups()
    {
        if (_groupsDirty && MessageBox.Show(this,
            UiText.English ? "Discard changes to your site groups?" : "Выйти без сохранения изменений в группах сайтов?",
            "VPN", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return false;
        EndGroupEdit();
        return true;
    }

    private void EndGroupEdit()
    {
        if (_beforeGroups is { } status && _tunnel?.Running == true && _groupTip == AiDetail.Text)
            (AiDetail.Text, AiDetail.Foreground) = status;
        _beforeGroups = null;
        _groupsDirty = false;
    }

    private void SelectGroupAt(int index)
    {
        _changingGroup = true;
        VpnGroupList.ItemsSource = null;
        VpnGroupList.ItemsSource = _groupEdits;
        _changingGroup = false;
        bool any = _groupEdits.Count > 0;
        VpnGroupEditor.Visibility = VpnGroupList.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        VpnGroupEmpty.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
        if (any)
        {
            VpnGroupList.SelectedIndex = index;
            VpnGroupList.ScrollIntoView(_groupEdits[index]);
        }
        else
        {
            VpnSiteInput.Clear();
            UpdateVpnSaveLabel();
            ShowVpnSiteHint();
        }
    }

    private void VpnGroup_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_changingGroup || CurrentGroup is not { } group) return;
        _changingGroup = true;
        try
        {
            VpnGroupName.Text = group.Name;
            VpnSiteInput.Text = group.Text;
            VpnSiteInput.CaretIndex = VpnSiteInput.Text.Length;
        }
        finally { _changingGroup = false; }
        ShowVpnSiteHint();
    }

    private void VpnGroupName_Changed(object sender, TextChangedEventArgs e)
    {
        if (_changingGroup || CurrentGroup is not { } group) return;
        _groupsDirty = true;
        group.Name = VpnGroupName.Text;
        group.Notify();
        UpdateVpnSaveLabel();
    }

    private void VpnGroupToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: GroupEdit group } toggle) return;
        group.Enabled = toggle.IsChecked == true;
        group.Notify();
        _groupsDirty = true;
        VpnGroupList.SelectedItem = group;
        ShowVpnSiteHint();
    }

    private void AddVpnGroup_Click(object sender, RoutedEventArgs e)
    {
        if (VpnGroupsBusy || _groupEdits.Count >= VpnGroups.Limit) return;
        if (CurrentGroup is { Text.Length: 0 })
        {
            VpnGroupName.Focus();
            VpnGroupName.SelectAll();
            GroupFeedback.Text = UiText.English ? "Enter the group name and at least one domain."
                : "Введите название группы и хотя бы один домен.";
            return;
        }
        if (!CollectGroups(out _)) return;
        _groupEdits.Add(NewGroupEdit());
        _groupsDirty = true;
        SelectGroupAt(_groupEdits.Count - 1);
        VpnGroupName.Focus();
        VpnGroupName.SelectAll();
    }

    private void DeleteVpnGroup_Click(object sender, RoutedEventArgs e)
    {
        if (VpnGroupsBusy || CurrentGroup is not { } group) return;
        if (group.Text.Length > 0 && MessageBox.Show(this,
            UiText.English ? $"Delete “{group.Title}” and its domain list?" : $"Удалить группу «{group.Title}» и её список доменов?",
            "VPN", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        int index = VpnGroupList.SelectedIndex;
        _groupEdits.RemoveAt(index);
        _groupsDirty = true;
        SelectGroupAt(Math.Min(index, _groupEdits.Count - 1));
    }

    private void UpdateVpnSaveLabel()
    {
        if (_changingGroup || VpnSitesPage.Visibility != Visibility.Visible) return;
        AddVpnGroup.IsEnabled = !VpnGroupsBusy && _groupEdits.Count < VpnGroups.Limit;
        SaveVpnSites.IsEnabled = DeleteVpnGroup.IsEnabled = !VpnGroupsBusy;
        var active = VpnGroups.Active(_groupEdits.Select(g => g.Value));
        bool reconnect = _tunnel?.Running == true && !VpnFullMode && !_customSites.SequenceEqual(active);
        bool stop = reconnect && active.Length == 0 && !VpnHasApps && Selection().Length == 0;
        SaveVpnSites.Content = !_groupsDirty ? (UiText.English ? "Done" : "Готово")
            : stop ? UiText.Get("Сохранить и отключить VPN")
            : reconnect ? (UiText.English ? "Save and reconnect" : "Сохранить и переподключить")
            : (UiText.English ? "Save" : "Сохранить");
        var total = _groupEdits.SelectMany(g => g.Domains).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        GroupFeedback.Foreground = total > VpnSites.Limit ? Amber : TelemetryGray;
        GroupFeedback.Text = (UiText.English ? $"VPN domains · {active.Length}   |   Total · {total}/{VpnSites.Limit}"
            : $"Через VPN · {active.Length}   |   Всего доменов · {total}/{VpnSites.Limit}");
    }

    private void ShowVpnSiteHint()
    {
        if (_changingGroup || VpnSitesPage.Visibility != Visibility.Visible) return;
        var group = CurrentGroup;
        if (group != null && group.Text != VpnSiteInput.Text)
        {
            group.Text = VpnSiteInput.Text;
            VpnSites.TryParse(group.Text, out var domains, out var error);
            group.Domains = domains;
            group.InvalidLine = error;
            group.Notify();
            _groupsDirty = true;
        }
        VpnExample.Visibility = string.IsNullOrEmpty(VpnSiteInput.Text) ? Visibility.Visible : Visibility.Collapsed;
        VpnDomainCount.Text = group?.Summary ?? "";
        AiDetail.Foreground = TelemetryGray;
        AiDetail.Text = _groupTip = group == null ? "" :
            group.Enabled && VpnSites.OverridesVideoRelay(group.Domains)
            ? VpnText("Видео с указанных серверов Google пойдёт через VPN в обход локального прокси YouTube.",
                "Video from these Google servers will use the VPN and skip the local YouTube proxy.")
            : group.Enabled && VpnSites.IncludesTwitch(group.Domains)
            ? (UiText.English ? "For twitch.tv, the VPN also covers the player and stream servers."
                : "Для twitch.tv через VPN также пойдут плеер и трансляции.")
            : !group.Enabled ? (UiText.English ? "This group is off. Other active groups can still route these sites."
                : "Группа выключена. Если сайт есть в другой включённой группе, он останется на VPN.")
            : (UiText.English ? "Enter one domain or link per line. Only the domain is saved. The rule includes subdomains."
                : "По одному домену или ссылке на строку. Сохраняется только домен. Правило действует и для поддоменов.");
        UpdateVpnSaveLabel();
    }

    private bool CollectGroups(out VpnSiteGroup[] next)
    {
        next = _groupEdits.Select(g => g.Value).ToArray();
        int index = _groupEdits.FindIndex(g => g.InvalidLine != 0);
        int line = index < 0 ? 0 : _groupEdits[index].InvalidLine;
        var issue = line == 0 ? VpnGroups.Validate(next, out index)
            : line == -1 ? VpnGroupError.DomainsLimit : VpnGroupError.Domain;
        if (issue == VpnGroupError.None) return true;
        VpnGroupList.SelectedIndex = index;
        VpnGroupList.ScrollIntoView(_groupEdits[index]);
        GroupFeedback.Foreground = Amber;
        GroupFeedback.Text = issue switch
        {
            VpnGroupError.Name => UiText.English ? "Enter a group name." : "Введите название группы.",
            VpnGroupError.Duplicate => UiText.English ? "This name is in use." : "Группа с таким названием уже есть.",
            VpnGroupError.Empty => UiText.English ? "Enter a domain or delete this group." : "Введите домен или удалите группу.",
            VpnGroupError.Domain => UiText.English ? $"Line {line} · Enter a domain or URL." : $"Строка {line} · Введите домен или ссылку.",
            VpnGroupError.GroupsLimit => UiText.English ? "Group limit reached." : "Достигнут лимит групп.",
            _ => UiText.English ? "Up to 100 unique domains across all groups." : "Во всех группах может быть до 100 разных доменов."
        };
        if (issue is VpnGroupError.Name or VpnGroupError.Duplicate) VpnGroupName.Focus();
        else VpnSiteInput.Focus();
        return false;
    }

    private async void SaveVpnSites_Click(object sender, RoutedEventArgs e)
    {
        if (VpnGroupsBusy) return;
        if (!_groupsDirty) { EndGroupEdit(); ShowAiPage(AiHome); return; }
        if (!CollectGroups(out var next)) return;
        if (!VpnGroups.Save(_settings, next, _settings.Save))
        {
            GroupFeedback.Foreground = Amber;
            GroupFeedback.Text = UiText.Get("Не удалось сохранить список сайтов.");
            return;
        }
        EndGroupEdit();
        var active = VpnGroups.Active(next);
        bool changed = !_customSites.SequenceEqual(active);
        _customSites = active;
        RefreshVpnSiteAction();
        ShowAiPage(AiHome);
        if (changed && _tunnel?.Running == true && !VpnFullMode)
            await ReapplyVpnSelectionAsync();
        else if (_tunnel == null)
            AiMessage(changed && active.Length > 0
                ? CustomLabel + UiText.Get(". Подключите VPN, чтобы применить список.")
                : UiText.English ? "Site groups saved." : "Группы сайтов сохранены.");
    }
}
