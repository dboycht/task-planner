using System.Globalization;
using System.Reflection;
using TaskPlanner.Sync;

namespace TaskPlanner.Windows;

public sealed class MainForm : Form
{
    private readonly ClientOptions _options;
    private SyncSession? _session;
    private bool _busy;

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
    private readonly Button _logoutButton = new() { Text = "退出登录", Width = 90, Height = 30 };
    private readonly Button _aboutButton = new() { Text = "关于", Width = 70, Height = 30 };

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
        _logoutButton.Click += (_, _) => Logout();
        _aboutButton.Click += (_, _) => ShowAbout();
        _listView.SelectedIndexChanged += (_, _) => UpdateButtons();
        FormClosed += (_, _) => _session?.Dispose();
        Shown += (_, _) => UpdateButtons();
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
        top.Controls.Add(_logoutButton);
        top.Controls.Add(_aboutButton);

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

        _listView.Columns.Add("标题", 280);
        _listView.Columns.Add("状态", 80);
        _listView.Columns.Add("描述", 300);
        _listView.Columns.Add("版本", 60);
        _listView.Columns.Add("更新时间", 150);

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
        _loginStatus.Text = "正在登录并同步...";
        try
        {
            _session?.Dispose();
            _session = new SyncSession(server, _options.DataDirectory);
            await _session.LoginAsync(account, password);
            var result = await _session.RefreshAsync();
            _passwordBox.Clear();
            _loginStatus.Text = "";
            ShowMain();
            UpdateList();
            SetStatus($"已登录 {_session.Account}：刷新 {result.Applied} 条变更（{result.Pages} 页），本地共 {_session.Tasks.Count} 条任务。");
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

    private async Task RefreshAsync()
    {
        if (_session is not { IsLoggedIn: true } session)
        {
            return;
        }
        _busy = true;
        UpdateButtons();
        try
        {
            var result = await session.RefreshAsync();
            UpdateList();
            SetStatus($"已刷新：{result.Applied} 条变更（{result.Pages} 页），本地共 {session.Tasks.Count} 条任务。");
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
        if (_session is not { IsLoggedIn: true } session)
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
            SetStatus($"已创建任务「{created.Title}」（版本 {created.Version}）。");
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
        if (_session is not { IsLoggedIn: true } session)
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
            SetStatus($"已完成任务「{updated.Title}」。");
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
        if (_session is not { IsLoggedIn: true } session)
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
            SetStatus($"已删除任务「{task.Title}」。");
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

    private void Logout()
    {
        _session?.Logout();
        _session?.Dispose();
        _session = null;
        ShowLogin();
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
        UpdateButtons();
    }

    private void ShowLogin()
    {
        _mainPanel.Visible = false;
        _loginPanel.Visible = true;
        _listView.Items.Clear();
        _statusLabel.Text = "";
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
            if (_session is { IsLoggedIn: true })
            {
                foreach (var task in _session.ActiveTasks)
                {
                    var item = new ListViewItem(new[]
                    {
                        task.Title,
                        StatusText(task.Status),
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
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var loggedIn = _session is { IsLoggedIn: true };
        var hasSelection = _listView.SelectedItems.Count == 1;
        _loginButton.Enabled = !_busy;
        _refreshButton.Enabled = !_busy && loggedIn;
        _createButton.Enabled = !_busy && loggedIn;
        _logoutButton.Enabled = !_busy && loggedIn;
        _aboutButton.Enabled = !_busy;
        _completeButton.Enabled = !_busy && loggedIn && hasSelection;
        _deleteButton.Enabled = !_busy && loggedIn && hasSelection;
    }

    private void HandleException(Exception ex)
    {
        if (ex is ApiException { StatusCode: 401 })
        {
            MessageBox.Show(this, "登录已过期，请重新登录。", "登录失效", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            Logout();
            return;
        }

        SetStatus(FriendlyMessage(ex));
        if (ex is ApiException { StatusCode: 409 })
        {
            MessageBox.Show(
                this,
                "任务已被其他客户端修改：请点击「刷新」获取最新数据。当前输入已保留。",
                "版本冲突",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
        else if (ex is ApiException { StatusCode: 410 })
        {
            MessageBox.Show(
                this,
                "任务已被其他端删除：请点击「刷新」更新列表。",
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
