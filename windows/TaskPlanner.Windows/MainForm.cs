using System.Globalization;
using System.Net.NetworkInformation;
using System.Reflection;
using TaskPlanner.Sync;

namespace TaskPlanner.Windows;

public sealed class MainForm : Form
{
    private readonly ClientOptions _options;
    private SyncSession? _session;
    private bool _busy;
    private readonly System.Windows.Forms.Timer _syncTimer = new() { Interval = 2000 };
    private bool _autoSyncRunning;
    private bool _autoRefreshDownlinkPending;
    private DateTime _nextAutoDownlinkUtc = DateTime.MinValue;
    private int _autoDownlinkFailures;
    private static readonly int[] AutoDownlinkBackoffSeconds = { 2, 5, 10, 30, 60 };

    private readonly Panel _loginPanel = new() { Dock = DockStyle.Fill };
    private readonly Panel _mainPanel = new() { Dock = DockStyle.Fill };

    private readonly TextBox _serverBox = new() { Width = 320 };
    private readonly TextBox _accountBox = new() { Width = 320 };
    private readonly TextBox _passwordBox = new() { Width = 320, UseSystemPasswordChar = true };
    private readonly Button _loginButton = new() { Text = "登录", Width = 120, Height = 32 };
    private readonly Label _loginStatus = new() { AutoSize = true, MaximumSize = new Size(620, 0) };

    private readonly Label _accountLabel = new() { AutoSize = true, Margin = new Padding(0, 6, 16, 0) };
    private readonly Button _refreshButton = new() { Text = "刷新", Width = 80, Height = 30 };
    private readonly Button _completeButton = new() { Text = "完成", Width = 80, Height = 30 };
    private readonly Button _deleteButton = new() { Text = "删除", Width = 80, Height = 30 };
    private readonly Button _conflictButton = new() { Text = "处理冲突", Width = 90, Height = 30 };
    private readonly Button _logoutButton = new() { Text = "退出登录", Width = 90, Height = 30 };
    private readonly Button _aboutButton = new() { Text = "关于", Width = 70, Height = 30 };
    private readonly Label _queueLabel = new() { AutoSize = true, Margin = new Padding(12, 6, 0, 0) };

    private readonly TextBox _titleBox = new() { Width = 260, PlaceholderText = "任务标题" };
    private readonly TextBox _descriptionBox = new() { Width = 360, PlaceholderText = "描述（可选）" };
    private readonly Button _createButton = new() { Text = "新建任务", Width = 100, Height = 30 };
    private readonly ListView _listView = new()
    {
        Dock = DockStyle.Fill,
        View = View.Details,
        FullRowSelect = true,
        MultiSelect = false,
        HideSelection = false,
    };
    private readonly Label _statusLabel = new()
    {
        Dock = DockStyle.Fill,
        Height = 28,
        TextAlign = ContentAlignment.MiddleLeft,
        AutoEllipsis = true,
    };

    public MainForm(ClientOptions options)
    {
        _options = options;
        Text = "Task Planner";
        Width = 1040;
        Height = 700;
        MinimumSize = new Size(820, 540);
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Microsoft YaHei UI", 9F);
        _serverBox.Text = options.ServerUrl;

        BuildLoginPanel();
        BuildMainPanel();
        Controls.Add(_mainPanel);
        Controls.Add(_loginPanel);
        _mainPanel.Visible = false;

        _loginButton.Click += async (_, _) => await LoginAsync();
        _refreshButton.Click += async (_, _) => await RefreshAsync();
        _createButton.Click += async (_, _) => await CreateAsync();
        _completeButton.Click += async (_, _) => await CompleteAsync();
        _deleteButton.Click += async (_, _) => await DeleteAsync();
        _conflictButton.Click += async (_, _) => await ResolveConflictAsync();
        _logoutButton.Click += (_, _) => Logout();
        _aboutButton.Click += (_, _) => ShowAbout();
        _listView.SelectedIndexChanged += (_, _) => UpdateButtons();
        _syncTimer.Tick += async (_, _) => await AutoSyncTickAsync();
        _syncTimer.Start();
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        FormClosed += (_, _) =>
        {
            _syncTimer.Stop();
            _syncTimer.Dispose();
            NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
            NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
            _session?.Dispose();
        };
        Shown += async (_, _) =>
        {
            UpdateButtons();
            await TryRestoreSavedSessionAsync();
        };
    }

    private void BuildLoginPanel()
    {
        var flow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoScroll = true,
            Padding = new Padding(28, 24, 28, 24),
        };

        flow.Controls.Add(new Label
        {
            Text = "Task Planner Windows 客户端",
            AutoSize = true,
            Font = new Font("Microsoft YaHei UI", 16F, FontStyle.Bold),
            Margin = new Padding(0, 0, 0, 18),
        });
        flow.Controls.Add(MakeLabel("服务器地址"));
        flow.Controls.Add(_serverBox);
        flow.Controls.Add(MakeLabel("账号"));
        flow.Controls.Add(_accountBox);
        flow.Controls.Add(MakeLabel("密码"));
        flow.Controls.Add(_passwordBox);
        flow.Controls.Add(_loginButton);
        flow.Controls.Add(_loginStatus);
        _loginPanel.Controls.Add(flow);
    }

    private void BuildMainPanel()
    {
        var top = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            Padding = new Padding(0, 4, 0, 4),
        };
        top.Controls.Add(_accountLabel);
        top.Controls.Add(_refreshButton);
        top.Controls.Add(_completeButton);
        top.Controls.Add(_deleteButton);
        top.Controls.Add(_conflictButton);
        top.Controls.Add(_logoutButton);
        top.Controls.Add(_aboutButton);
        top.Controls.Add(_queueLabel);

        var createRow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = true,
            Padding = new Padding(0, 4, 0, 4),
        };
        createRow.Controls.Add(_titleBox);
        createRow.Controls.Add(_descriptionBox);
        createRow.Controls.Add(_createButton);

        _listView.Columns.Add("标题", 240);
        _listView.Columns.Add("状态", 70);
        _listView.Columns.Add("同步", 95);
        _listView.Columns.Add("描述", 250);
        _listView.Columns.Add("版本", 55);
        _listView.Columns.Add("更新时间", 135);

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            Padding = new Padding(10),
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(top, 0, 0);
        layout.Controls.Add(createRow, 0, 1);
        layout.Controls.Add(_listView, 0, 2);
        layout.Controls.Add(_statusLabel, 0, 3);
        _mainPanel.Controls.Add(layout);
    }

    private static Label MakeLabel(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Margin = new Padding(0, 10, 0, 2),
    };

    private async Task LoginAsync()
    {
        if (_busy)
        {
            return;
        }
        var server = _serverBox.Text.Trim();
        var account = _accountBox.Text.Trim();
        var password = _passwordBox.Text;
        if (server.Length == 0 || account.Length == 0 || password.Length == 0)
        {
            _loginStatus.Text = "请填写服务器地址、账号和密码。";
            return;
        }

        _busy = true;
        UpdateButtons();
        _loginStatus.Text = "正在登录...";
        try
        {
            _session?.Dispose();
            var session = new SyncSession(server, _options.DataDirectory);
            _session = session;
            await session.LoginAsync(account, password);
            _passwordBox.Clear();
            _loginStatus.Text = "";
            ResetAutoSyncState();
            ShowMain();
            UpdateList();
            await InitialSyncAfterSessionAsync(session, $"已登录 {session.Account}");
        }
        catch (Exception ex)
        {
            _session?.Dispose();
            _session = null;
            _loginStatus.Text = FriendlyMessage(ex);
        }
        finally
        {
            _busy = false;
            UpdateButtons();
        }
    }

    private async Task TryRestoreSavedSessionAsync()
    {
        if (_busy || _session is not null)
        {
            return;
        }
        _busy = true;
        UpdateButtons();
        try
        {
            var session = new SyncSession(_options.ServerUrl, _options.DataDirectory);
            if (!session.TryRestoreSavedSession())
            {
                session.Dispose();
                return;
            }
            _session = session;
            ResetAutoSyncState();
            ShowMain();
            UpdateList();
            await InitialSyncAfterSessionAsync(session, $"已恢复上次登录 {session.Account}");
        }
        catch (DataDirectoryInUseException ex)
        {
            _loginStatus.Text = ex.Message;
        }
        catch (Exception ex)
        {
            _session?.Dispose();
            _session = null;
            _loginStatus.Text = FriendlyMessage(ex);
        }
        finally
        {
            _busy = false;
            UpdateButtons();
        }
    }

    private async Task InitialSyncAfterSessionAsync(SyncSession session, string prefix)
    {
        var messages = new List<string>();
        FlushResult? flush = null;
        try
        {
            flush = await session.FlushAsync();
            if (flush.AuthExpired)
            {
                HandleAuthExpired();
                return;
            }
            if (flush.Completed > 0)
            {
                messages.Add($"补传 {flush.Completed} 笔");
            }
            if (flush.SkippedForBackoff)
            {
                messages.Add("正在等待网络退避重试");
            }
        }
        catch (Exception ex)
        {
            messages.Add(FriendlyMessage(ex));
        }

        if (flush is { TransientFailure: true })
        {
            messages.Add("离线模式：网络不可用，待同步操作将自动重试");
        }
        else
        {
            try
            {
                var result = await session.RefreshAsync();
                messages.Add($"刷新 {result.Applied} 条变更（{result.Pages} 页）");
            }
            catch (ApiException ex) when (ex.StatusCode == 401)
            {
                HandleAuthExpired();
                return;
            }
            catch (Exception ex)
            {
                messages.Add("离线模式：" + FriendlyMessage(ex));
            }
        }

        if (session.TokenExpired)
        {
            messages.Add("登录令牌可能已过期，联网后如提示请重新登录");
        }
        if (session.RetainedPendingCount > 0)
        {
            messages.Add($"另有旧数据库实例的 {session.RetainedPendingCount} 笔待同步操作已保留，未发送到当前库");
        }
        UpdateList();
        ResetAutoSyncState();
        SetStatus($"{prefix}：{string.Join("；", messages)}；本地共 {session.Tasks.Count} 条任务。{SyncSummary(session)}");
    }

    private async Task RefreshAsync()
    {
        if (_busy || _session is not { IsLoggedIn: true } session)
        {
            return;
        }
        _busy = true;
        UpdateButtons();
        try
        {
            var flush = await session.FlushAsync(force: true);
            if (flush.AuthExpired)
            {
                HandleAuthExpired();
                return;
            }
            if (flush.TransientFailure)
            {
                UpdateList();
                SetStatus($"网络不可用：刷新失败，待同步 {flush.Pending} 笔将在恢复后自动重试。{SyncSummary(session)}");
                return;
            }
            var result = await session.RefreshAsync();
            UpdateList();
            ResetAutoSyncState();
            var parts = new List<string> { $"刷新 {result.Applied} 条变更（{result.Pages} 页）" };
            if (flush.Completed > 0)
            {
                parts.Add($"补传 {flush.Completed} 笔");
            }
            SetStatus($"已刷新：{string.Join("，", parts)}，本地共 {session.Tasks.Count} 条任务。{SyncSummary(session)}");
        }
        catch (ApiException ex) when (ex.StatusCode == 401)
        {
            HandleAuthExpired();
        }
        catch (Exception ex)
        {
            HandleException(ex);
        }
        finally
        {
            _busy = false;
            UpdateButtons();
        }
    }

    private async Task CreateAsync()
    {
        if (_busy || _session is not { IsLoggedIn: true } session)
        {
            return;
        }
        if (string.IsNullOrWhiteSpace(_titleBox.Text))
        {
            SetStatus("请输入任务标题。");
            _titleBox.Focus();
            return;
        }

        _busy = true;
        UpdateButtons();
        try
        {
            var created = await session.CreateAsync(_titleBox.Text, _descriptionBox.Text);
            _titleBox.Clear();
            _descriptionBox.Clear();
            UpdateList();
            SetStatus(OperationStatus(session, created.Id, $"已创建任务「{created.Title}」"));
        }
        catch (ApiException ex) when (ex.StatusCode == 401)
        {
            HandleAuthExpired();
        }
        catch (Exception ex)
        {
            HandleException(ex);
        }
        finally
        {
            _busy = false;
            UpdateButtons();
        }
    }

    private async Task CompleteAsync()
    {
        if (_busy || _session is not { IsLoggedIn: true } session)
        {
            return;
        }
        if (SelectedTask() is not { } task)
        {
            SetStatus("请先选择一条任务。");
            return;
        }

        _busy = true;
        UpdateButtons();
        try
        {
            var updated = await session.CompleteAsync(task);
            UpdateList();
            SetStatus(OperationStatus(session, task.Id, $"已完成任务「{updated.Title}」"));
        }
        catch (ApiException ex) when (ex.StatusCode == 401)
        {
            HandleAuthExpired();
        }
        catch (Exception ex)
        {
            HandleException(ex);
        }
        finally
        {
            _busy = false;
            UpdateButtons();
        }
    }

    private async Task DeleteAsync()
    {
        if (_busy || _session is not { IsLoggedIn: true } session)
        {
            return;
        }
        if (SelectedTask() is not { } task)
        {
            SetStatus("请先选择一条任务。");
            return;
        }
        var choice = MessageBox.Show(
            this,
            $"确定删除任务「{task.Title}」？",
            "确认删除",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question);
        if (choice != DialogResult.Yes)
        {
            return;
        }

        _busy = true;
        UpdateButtons();
        try
        {
            await session.DeleteAsync(task);
            UpdateList();
            SetStatus(OperationStatus(session, task.Id, $"已删除任务「{task.Title}」"));
        }
        catch (ApiException ex) when (ex.StatusCode == 401)
        {
            HandleAuthExpired();
        }
        catch (Exception ex)
        {
            HandleException(ex);
        }
        finally
        {
            _busy = false;
            UpdateButtons();
        }
    }

    private async Task AutoSyncTickAsync()
    {
        if (_autoSyncRunning || _busy)
        {
            return;
        }
        if (_session is not { IsLoggedIn: true } session)
        {
            return;
        }
        if (!session.HasRunnablePending
            && !(_autoRefreshDownlinkPending && DateTime.UtcNow >= _nextAutoDownlinkUtc))
        {
            UpdateQueueLabel();
            return;
        }

        _autoSyncRunning = true;
        try
        {
            if (session.HasRunnablePending)
            {
                var result = await session.FlushAsync();
                if (!ReferenceEquals(_session, session))
                {
                    return;
                }
                if (result.AuthExpired)
                {
                    HandleAuthExpired();
                    return;
                }
                if (result.TransientFailure || result.SkippedForBackoff)
                {
                    if (result.TransientFailure)
                    {
                        SetStatus($"网络不可用：待同步 {result.Pending} 笔，稍后自动重试。{SyncSummary(session)}");
                    }
                    return;
                }
                if (result.Completed > 0 || result.Conflicts > 0)
                {
                    UpdateList();
                    var parts = new List<string>();
                    if (result.Completed > 0)
                    {
                        parts.Add($"自动补传 {result.Completed} 笔");
                    }
                    if (result.Conflicts > 0)
                    {
                        parts.Add("存在冲突，请选中任务后点击「处理冲突」");
                    }
                    SetStatus(string.Join("；", parts) + "。" + SyncSummary(session));
                }
                _autoRefreshDownlinkPending = true;
                _nextAutoDownlinkUtc = DateTime.MinValue;
            }

            if (_autoRefreshDownlinkPending && DateTime.UtcNow >= _nextAutoDownlinkUtc)
            {
                try
                {
                    var refresh = await session.RefreshAsync();
                    if (!ReferenceEquals(_session, session))
                    {
                        return;
                    }
                    _autoRefreshDownlinkPending = false;
                    _autoDownlinkFailures = 0;
                    _nextAutoDownlinkUtc = DateTime.MinValue;
                    UpdateList();
                    SetStatus(
                        $"已自动同步：刷新 {refresh.Applied} 条变更（{refresh.Pages} 页），"
                        + $"本地共 {session.Tasks.Count} 条任务。{SyncSummary(session)}");
                }
                catch (ApiException ex) when (ex.StatusCode == 401)
                {
                    if (ReferenceEquals(_session, session))
                    {
                        HandleAuthExpired();
                    }
                    return;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    if (!ReferenceEquals(_session, session))
                    {
                        return;
                    }
                    _autoDownlinkFailures++;
                    var index = Math.Min(_autoDownlinkFailures - 1, AutoDownlinkBackoffSeconds.Length - 1);
                    _nextAutoDownlinkUtc = DateTime.UtcNow.AddSeconds(AutoDownlinkBackoffSeconds[index]);
                    SetStatus($"自动同步暂不可用：{FriendlyMessage(ex)}；稍后重试。{SyncSummary(session)}");
                }
            }
        }
        catch (ApiException ex) when (ex.StatusCode == 401)
        {
            if (ReferenceEquals(_session, session))
            {
                HandleAuthExpired();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_session, session))
            {
                SetStatus(FriendlyMessage(ex));
            }
        }
        finally
        {
            _autoSyncRunning = false;
        }
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (e.IsAvailable)
        {
            QueueNetworkSync();
        }
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        try
        {
            if (NetworkInterface.GetIsNetworkAvailable())
            {
                QueueNetworkSync();
            }
        }
        catch (NetworkInformationException)
        {
        }
    }

    private void QueueNetworkSync()
    {
        if (IsDisposed || !IsHandleCreated)
        {
            return;
        }
        try
        {
            BeginInvoke(new Action(SignalNetworkAvailable));
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void SignalNetworkAvailable()
    {
        if (IsDisposed || _session is not { IsLoggedIn: true })
        {
            return;
        }
        _autoRefreshDownlinkPending = true;
        _autoDownlinkFailures = 0;
        _nextAutoDownlinkUtc = DateTime.MinValue;
        _ = AutoSyncTickAsync();
    }

    private void ResetAutoSyncState()
    {
        _autoRefreshDownlinkPending = false;
        _autoDownlinkFailures = 0;
        _nextAutoDownlinkUtc = DateTime.MinValue;
    }

    private async Task ResolveConflictAsync()
    {
        if (_busy || _session is not { IsLoggedIn: true } session)
        {
            return;
        }
        if (SelectedTask() is not { } task)
        {
            return;
        }
        var conflict = session.GetConflict(task.Id);
        if (conflict is null)
        {
            return;
        }
        var pending = session.CountPendingForTask(task.Id);
        var detail = conflict.Reason switch
        {
            "version_conflict" => $"云端已有更新版本（v{conflict.Remote?.Version ?? 0}）。",
            "remote_deleted" => "任务已在云端删除。",
            "task_not_found" => "云端找不到该任务。",
            _ => conflict.Message,
        };
        var choice = MessageBox.Show(
            this,
            $"任务「{task.Title}」存在同步冲突：{detail}\n本地还有 {pending} 笔待同步操作。\n\n"
            + "选择「是」：放弃本地待同步操作，采用云端当前状态（云端无内容时移除本地任务）。\n"
            + "选择「否」：保留本地待同步操作，稍后处理。",
            "处理冲突",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning);
        if (choice != DialogResult.Yes)
        {
            return;
        }
        _busy = true;
        UpdateButtons();
        try
        {
            await session.ResolveConflictWithRemoteAsync(task.Id);
            UpdateList();
            SetStatus($"已按云端状态处理任务「{task.Title}」的冲突。{SyncSummary(session)}");
        }
        catch (Exception ex)
        {
            HandleException(ex);
        }
        finally
        {
            _busy = false;
            UpdateButtons();
        }
    }

    private void HandleAuthExpired(string? message = null)
    {
        if (IsDisposed)
        {
            return;
        }
        var notice = message ?? "登录已过期，请重新登录。待同步操作已保留，重新登录同账号后会继续补传。";
        MessageBox.Show(
            this,
            notice,
            "登录失效",
            MessageBoxButtons.OK,
            MessageBoxIcon.Warning);
        Logout();
        if (!IsDisposed)
        {
            _loginStatus.Text = notice;
        }
    }

    private void Logout()
    {
        var previousAccount = _session?.Account;
        _session?.Logout();
        _session?.Dispose();
        _session = null;
        ResetAutoSyncState();
        ShowLogin();
        if (!string.IsNullOrWhiteSpace(previousAccount))
        {
            _accountBox.Text = previousAccount;
        }
    }

    private void ShowMain()
    {
        if (_session is null)
        {
            return;
        }
        _loginPanel.Visible = false;
        _mainPanel.Visible = true;
        _accountLabel.Text = $"账号：{_session.Account}    服务器：{_session.ServerUrl}";
        UpdateQueueLabel();
        UpdateButtons();
    }

    private void ShowLogin()
    {
        _mainPanel.Visible = false;
        _loginPanel.Visible = true;
        _listView.Items.Clear();
        _statusLabel.Text = "";
        _queueLabel.Text = "";
        _passwordBox.Clear();
        _passwordBox.Focus();
        UpdateButtons();
    }

    private void UpdateList()
    {
        _listView.BeginUpdate();
        try
        {
            _listView.Items.Clear();
            if (_session is { IsLoggedIn: true } session)
            {
                foreach (var task in session.ActiveTasks)
                {
                    var item = new ListViewItem(new[]
                    {
                        task.Title,
                        task.Deleted ? "已删除" : StatusText(task.Status),
                        session.GetTaskSyncLabel(task.Id),
                        OneLine(task.Description),
                        task.Version.ToString(CultureInfo.InvariantCulture),
                        FormatUnixMs(task.UpdatedAt),
                    })
                    {
                        Tag = task,
                    };
                    _listView.Items.Add(item);
                }
            }
        }
        finally
        {
            _listView.EndUpdate();
        }
        UpdateQueueLabel();
        UpdateButtons();
    }

    private void UpdateQueueLabel()
    {
        _queueLabel.Text = _session is { IsLoggedIn: true } session
            ? $"待同步 {session.PendingCount} 笔 · 冲突 {session.ConflictCount} 个"
            : "";
    }

    private void UpdateButtons()
    {
        var loggedIn = _session is { IsLoggedIn: true };
        var selected = SelectedTask();
        var selectedConflict = selected is not null && _session?.GetConflict(selected.Id) is not null;
        var canOperate = !_busy && loggedIn && selected is { Deleted: false } && !selectedConflict;
        _loginButton.Enabled = !_busy;
        _refreshButton.Enabled = !_busy && loggedIn;
        _createButton.Enabled = !_busy && loggedIn;
        _logoutButton.Enabled = !_busy && loggedIn;
        _aboutButton.Enabled = !_busy;
        _completeButton.Enabled = canOperate && selected is { Status: not "DONE" };
        _deleteButton.Enabled = canOperate;
        _conflictButton.Enabled = !_busy && loggedIn && selectedConflict;
    }

    private void HandleException(Exception ex)
    {
        if (ex is ApiException { StatusCode: 401 })
        {
            HandleAuthExpired();
            return;
        }

        SetStatus(FriendlyMessage(ex));
        if (ex is ApiException { StatusCode: 409 })
        {
            MessageBox.Show(
                this,
                "任务已被其他客户端修改，本地待同步操作已保留。请选中该任务点击「处理冲突」。",
                "版本冲突",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
        else if (ex is ApiException { StatusCode: 410 })
        {
            MessageBox.Show(
                this,
                "任务已被其他端删除，本地待同步内容已保留。请选中该任务点击「处理冲突」。",
                "任务已删除",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
        else
        {
            MessageBox.Show(this, FriendlyMessage(ex), "操作失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private TaskDto? SelectedTask() =>
        _listView.SelectedItems.Count == 1 ? _listView.SelectedItems[0].Tag as TaskDto : null;

    private void SetStatus(string text) => _statusLabel.Text = text;

    private static string SyncSummary(SyncSession session) =>
        $"待同步 {session.PendingCount} 笔，冲突 {session.ConflictCount} 个。";

    private static string OperationStatus(SyncSession session, string taskId, string successText)
    {
        if (session.GetConflict(taskId) is not null)
        {
            return $"{successText}：已保存在本地，但与云端冲突，请选中任务后点击「处理冲突」。{SyncSummary(session)}";
        }
        var pending = session.CountPendingForTask(taskId);
        if (pending > 0)
        {
            return $"{successText}：已保存在本地，待同步（{pending} 笔）。{SyncSummary(session)}";
        }
        return $"{successText}。{SyncSummary(session)}";
    }

    private static string StatusText(string status) => status switch
    {
        "DONE" => "已完成",
        "DOING" => "进行中",
        _ => "待办",
    };

    private static string OneLine(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }
        var oneLine = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return oneLine.Length <= 120 ? oneLine : oneLine[..120] + "…";
    }

    private static string FormatUnixMs(long value)
    {
        if (value <= 0)
        {
            return "";
        }
        try
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(value).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        }
        catch (ArgumentOutOfRangeException)
        {
            return "";
        }
    }

    private static string FriendlyMessage(Exception ex) => ex switch
    {
        DataDirectoryInUseException inUse => inUse.Message,
        ApiException { ErrorCode: "missing_database_id" } => "服务端版本过旧：未提供数据库实例标识，请升级本地同步服务。",
        ApiException { ErrorCode: "insecure_http" } => "非本机服务器必须使用 HTTPS；已阻止通过明文 HTTP 发送账号或令牌。",
        ApiException { ErrorCode: "insecure_redirect" } => "服务器返回的重定向会降级或使用不安全地址，已阻止请求。",
        ApiException { ErrorCode: "redirect_not_allowed" } => "服务器重定向到其他来源，已阻止请求。",
        ApiException { ErrorCode: "too_many_redirects" } => "服务器重定向次数过多，已停止请求。",
        ApiException { ErrorCode: "invalid_redirect" } => "服务器返回了无效的重定向地址，已阻止请求。",
        ApiException { StatusCode: 401, ErrorCode: "invalid_credentials" } => "账号或密码错误，请重新输入。",
        ApiException { StatusCode: 401 } => "登录已过期或凭证无效，请重新登录。",
        ApiException { StatusCode: 409 } => "与服务端版本冲突，请刷新后重试。",
        ApiException { StatusCode: 410 } => "任务已被其他客户端删除，请刷新。",
        ApiException { StatusCode: 404 } => "任务不存在或已被删除，请刷新。",
        ApiException api => $"服务端返回错误：HTTP {api.StatusCode}（{api.ErrorCode}）。",
        HttpRequestException => "无法连接服务器，请确认本地服务已启动、地址正确。",
        TaskCanceledException => "请求超时，请检查网络或服务器。",
        ArgumentException arg => arg.Message,
        _ => "操作失败：" + ex.Message,
    };

    private void ShowAbout()
    {
        var assembly = typeof(MainForm).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                      ?? assembly.GetName().Version?.ToString()
                      ?? "未知";
        MessageBox.Show(
            this,
            $"Task Planner Windows 客户端\n版本：{version}\n作者：Mizuki\n仓库：https://github.com/dboycht/task-planner\n许可证：见项目 README（当前标注为待定）",
            "关于",
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);
    }
}
