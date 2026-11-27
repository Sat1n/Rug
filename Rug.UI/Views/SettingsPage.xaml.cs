using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Rug.Mcp;
using Rug.UI.Helpers;
using Rug.UI.Services;
using Rug.UI.ViewModels;
using Windows.ApplicationModel.DataTransfer;

namespace Rug.UI.Views;

public sealed partial class SettingsPage : Page
{
    public SettingsViewModel ViewModel { get; }
    private readonly McpConnections _connections;
    private readonly DispatcherQueueTimer _timer;
    private CancellationTokenSource? _scopeLoad;
    private int _visit;
    private bool _visible;
    private McpConnectionRow[] _rows = [];
    private readonly WebhookNotifications _webhook;
    private string _webhookNotice = "";
    private bool _webhookBusy;

    public SettingsPage()
    {
        ViewModel = App.GetService<SettingsViewModel>();
        _connections = App.GetService<McpConnections>();
        _webhook = App.GetService<WebhookNotifications>();
        InitializeComponent();
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(500);
        _timer.Tick += (_, _) => { RefreshGrants(); RefreshWebhook(); };
        Loaded += async (_, _) =>
        {
            _visible = true;
            _visit++;
            RefreshGrants();
            RefreshWebhook();
            _timer.Start();
            await RefreshScopesAsync();
        };
        Unloaded += (_, _) =>
        {
            _visible = false;
            _visit++;
            _timer.Stop();
            // The unsubmitted destination and retry choice belong to this visit only.
            _webhookNotice = "";
            WebhookAddress.Password = null;
            WebhookRetry.IsChecked = false;
            if (_scopeLoad is { } load) _ = load.CancelAsync();
            _scopeLoad = null;
        };
    }

    private bool Current(int visit) => _visible && _visit == visit && !_connections.IsClosed;
    private McpScopeChoice? Selection => (McpScopes.SelectedItem as ComboBoxItem)?.Tag as McpScopeChoice;
    private McpConnectionRow? SelectedGrant => (McpGrants.SelectedItem as ComboBoxItem)?.Tag as McpConnectionRow;

    private async Task RefreshScopesAsync()
    {
        int visit = _visit;
        if (!Current(visit) || _scopeLoad is not null) return;
        using var load = new CancellationTokenSource();
        _scopeLoad = load;
        try
        {
            var choices = await _connections.ReadChoicesAsync(load.Token);
            if (!Current(visit)) return;
            var selected = Selection;
            var items = choices.Select(choice => new ComboBoxItem { Content = choice.Label, Tag = choice }).ToArray();
            McpScopes.ItemsSource = items;
            McpScopes.SelectedItem = items.FirstOrDefault(item => selected is not null && item.Tag is McpScopeChoice choice &&
                choice.Installation == selected.Installation && choice.Run == selected.Run);
        }
        catch (OperationCanceledException) { }
        catch (Exception) { if (Current(visit)) McpStatus.Text = "暂时无法读取授权范围。"; }
        finally { if (ReferenceEquals(_scopeLoad, load)) _scopeLoad = null; }
    }

    private async void McpRefresh_Click(object sender, RoutedEventArgs args) => await RefreshScopesAsync();

    private void RefreshGrants(Guid? requested = null)
    {
        if (!Current(_visit)) return;
        McpHostIdentity.Text = _connections.HostInstanceId is { } host ? host.ToString("D") : "尚未创建连接";
        var rows = _connections.Snapshot().ToArray();
        var selected = requested ?? SelectedGrant?.Id;
        if (!_rows.SequenceEqual(rows))
        {
            _rows = rows;
            McpGrants.ItemsSource = rows.Select(row => new ComboBoxItem { Content = Format(row), Tag = row }).ToArray();
        }
        if (McpGrants.ItemsSource is ComboBoxItem[] items && SelectedGrant?.Id != selected)
            McpGrants.SelectedItem = items.FirstOrDefault(item => (item.Tag as McpConnectionRow)?.Id == selected);
        UpdateButtons();
    }

    private static string Format(McpConnectionRow row)
    {
        string state = row.State switch
        {
            InspectionConnectionState.Waiting => "等待连接",
            InspectionConnectionState.Connected => "已连接",
            InspectionConnectionState.Revoking => "正在撤销",
            InspectionConnectionState.Expired => "已过期",
            InspectionConnectionState.Failed => "连接失败",
            _ => "已结束"
        };
        return $"{state} · {row.Scope} · {row.Id.ToString("N")[..8]}" +
            (row.Issue == InspectionConnectionIssue.ActiveCapacity ? " · 活跃连接已满" : "");
    }

    private void McpSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!Current(_visit)) return;
        if (ReferenceEquals(sender, McpScopes) && !_connections.IsCreating) McpStatus.Text = "";
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var selected = SelectedGrant;
        bool creating = _connections.IsCreating;
        McpCreate.IsEnabled = !creating && Selection is not null;
        McpCancel.IsEnabled = creating;
        McpRevokeAll.IsEnabled = creating || _rows.Any(row => row.CanRevoke);
        McpRevoke.IsEnabled = selected?.CanRevoke == true;
        McpLaunch.Text = selected?.LaunchJson ?? "";
        McpCopy.IsEnabled = selected?.LaunchJson is not null;
    }

    private async void McpCreate_Click(object sender, RoutedEventArgs args)
    {
        var scope = Selection;
        Guid action = Guid.NewGuid();
        string? installation = UiActionAudit.Installation(scope?.Installation);
        UiActionAudit.Write(action, "create", "entry", scope?.Run, installation: installation);
        if (scope is null || !Current(_visit) || _connections.IsCreating)
        {
            UiActionAudit.Write(action, "create", "completed", result: "NotAdmitted");
            return;
        }
        int visit = _visit;
        McpStatus.Text = "正在创建 · " + scope.Label;
        try
        {
            UiActionAudit.Write(action, "create", "manager", scope.Run, installation: installation);
            var creation = _connections.CreateAsync(scope);
            UpdateButtons();
            Guid id = await creation;
            UiActionAudit.Write(action, "create", "completed", scope.Run, id, installation, "Created");
            if (!Current(visit)) return;
            if (!_connections.Snapshot().Any(row => row.Id == id && row.CanRevoke)) return;
            McpStatus.Text = "授权已创建 · " + scope.Label;
            RefreshGrants(id);
        }
        catch (OperationCanceledException)
        {
            UiActionAudit.Write(action, "create", "completed", result: "Cancelled");
            if (Current(visit)) McpStatus.Text = "创建已取消。";
        }
        catch (Exception error)
        {
            UiActionAudit.Write(action, "create", "completed", result: error.GetType().Name);
            if (Current(visit)) McpStatus.Text = error switch
            {
                InvalidOperationException { Message: "ScopeChanged" } => "所选安装或运行已变化，请刷新范围。",
                InvalidOperationException { Message: "PendingCapacity" } => "待连接授权已满。",
                InvalidOperationException { Message: "ConnectionBusy" } => "正在处理另一个授权操作。",
                _ => "无法创建连接。请检查中继部署和描述文件目录。"
            };
        }
        finally { if (Current(visit)) RefreshGrants(); }
    }

    private async Task ApplyAsync(Func<Task> operation, string? completed = null)
    {
        int visit = _visit;
        if (!Current(visit)) return;
        try
        {
            var pending = operation();
            RefreshGrants();
            await pending;
            if (Current(visit) && completed is not null) McpStatus.Text = completed;
        }
        catch (Exception) { if (Current(visit)) McpStatus.Text = "连接清理失败。"; }
        finally { if (Current(visit)) RefreshGrants(); }
    }

    private async void McpCancel_Click(object sender, RoutedEventArgs args) => await ApplyAsync(_connections.CancelCreateAsync);
    private async void McpRevokeAll_Click(object sender, RoutedEventArgs args) =>
        await ApplyAsync(_connections.RevokeAllAsync, "连接已撤销。");
    private async void McpRevoke_Click(object sender, RoutedEventArgs args)
    {
        Guid action = Guid.NewGuid();
        var item = SelectedGrant;
        UiActionAudit.Write(action, "revoke", "entry", connectionId: item?.Id);
        if (item is not { CanRevoke: true } || !Current(_visit))
        {
            UiActionAudit.Write(action, "revoke", "completed", result: "NotAdmitted");
            return;
        }
        await ApplyAsync(async () =>
        {
            UiActionAudit.Write(action, "revoke", "manager", connectionId: item.Id);
            try
            {
                await _connections.RevokeAsync(item.Id);
                UiActionAudit.Write(action, "revoke", "completed", connectionId: item.Id, result: "Drained");
            }
            catch (Exception error)
            {
                UiActionAudit.Write(action, "revoke", "completed", connectionId: item.Id, result: error.GetType().Name);
                throw;
            }
        }, "已撤销连接 · " + item.Id.ToString("N")[..8]);
    }

    private void RefreshWebhook()
    {
        if (!Current(_visit)) return;
        WebhookNotificationRow row = _webhook.Snapshot();
        // Both buttons follow the host: a revoked generation that is still releasing keeps Enable
        // closed, and Revoke is offered for a delivering destination only.
        WebhookEnable.IsEnabled = !_webhookBusy && row.CanEnable;
        WebhookAddress.IsEnabled = WebhookRetry.IsEnabled = WebhookEnable.IsEnabled;
        WebhookRevoke.IsEnabled = !_webhookBusy && row.CanRevoke;
        WebhookStatus.Text = _webhookNotice.Length == 0 ? row.State : $"{_webhookNotice} · {row.State}";
        WebhookDelivery.Text = row.Delivery;
        WebhookPolicy.Text = row.RetryEnabled switch
        {
            true => "当前策略：遇到 429 或 503 时重试",
            false => "当前策略：单次投递",
            null => ""
        };
    }

    private void WebhookAddress_PasswordChanged(object sender, RoutedEventArgs args)
    {
        if (!Current(_visit)) return;
        _webhookNotice = "";
        RefreshWebhook();
    }

    private async void WebhookEnable_Click(object sender, RoutedEventArgs args)
    {
        Guid action = Guid.NewGuid();
        // Read once and dropped: the address is passed to the host and never kept on this page.
        string address = WebhookAddress.Password ?? "";
        bool retryEnabled = WebhookRetry.IsChecked == true;
        UiActionAudit.Write(action, "webhook-enable", "entry");
        if (!Current(_visit) || _webhookBusy || !_webhook.Snapshot().CanEnable)
        {
            UiActionAudit.Write(action, "webhook-enable", "completed", result: "NotAdmitted");
            return;
        }
        int visit = _visit;
        if (address.Trim().Length == 0)
        {
            _webhookNotice = "请输入 HTTPS 地址。";
            UiActionAudit.Write(action, "webhook-enable", "completed", result: "EmptyAddress");
            RefreshWebhook();
            return;
        }
        _webhookBusy = true;
        _webhookNotice = "";
        RefreshWebhook();
        try
        {
            UiActionAudit.Write(action, "webhook-enable", "manager");
            await _webhook.EnableAsync(address, retryEnabled);
            UiActionAudit.Write(action, "webhook-enable", "completed", result: "Enabled");
            if (Current(visit))
            {
                WebhookAddress.Password = null;
                WebhookRetry.IsChecked = false;
            }
        }
        catch (Exception error)
        {
            // Fixed texts by exception type only; no exception message reaches the page or the audit.
            UiActionAudit.Write(action, "webhook-enable", "completed", result: error.GetType().Name);
            _webhookNotice = error switch
            {
                UriFormatException or ArgumentException => "地址无效：需要完整的 HTTPS 地址，且不能包含账号信息。",
                ObjectDisposedException => "宿主正在关闭。",
                InvalidOperationException => "现在无法启用：请先撤销，或等待上一代清理完成。",
                _ => "无法启用 Webhook 通知。"
            };
        }
        finally
        {
            _webhookBusy = false;
            if (Current(visit)) RefreshWebhook();
        }
    }

    private async void WebhookRevoke_Click(object sender, RoutedEventArgs args)
    {
        Guid action = Guid.NewGuid();
        UiActionAudit.Write(action, "webhook-revoke", "entry");
        if (!Current(_visit) || _webhookBusy || !_webhook.Snapshot().CanRevoke)
        {
            UiActionAudit.Write(action, "webhook-revoke", "completed", result: "NotAdmitted");
            return;
        }
        // The admission read and this flag both run on the UI thread, and the host closes admission
        // synchronously inside RevokeAsync: a repeated click finds no delivering destination and
        // never starts a second revoke.
        int visit = _visit;
        _webhookBusy = true;
        _webhookNotice = "";
        RefreshWebhook();
        try
        {
            UiActionAudit.Write(action, "webhook-revoke", "manager");
            // Returns with the shared shutdown budget whether or not the old generation has drained.
            await _webhook.RevokeAsync();
            UiActionAudit.Write(action, "webhook-revoke", "completed", result: "BudgetReturned");
        }
        catch (Exception error)
        {
            UiActionAudit.Write(action, "webhook-revoke", "completed", result: error.GetType().Name);
            _webhookNotice = "撤销未完成。";
        }
        finally
        {
            _webhookBusy = false;
            // A late completion after this page was left must not touch the page; a reopened page
            // reads the current host state on its own.
            if (Current(visit)) RefreshWebhook();
        }
    }

    private void McpCopy_Click(object sender, RoutedEventArgs args)
    {
        if (!Current(_visit) || SelectedGrant?.LaunchJson is not { } launch) return;
        try { var data = new DataPackage(); data.SetText(launch); Clipboard.SetContent(data); }
        catch (Exception) { McpStatus.Text = "无法复制启动参数。"; }
    }
}
