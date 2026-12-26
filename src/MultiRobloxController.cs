using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

// MultiRoblox Controller — launch, monitor and close many Roblox clients,
// with a per-account launcher (login / password / .ROBLOSECURITY cookie).
internal sealed class ControllerForm : Form
{
    private Mutex _singletonMutex;
    private Mutex _singletonEventBlocker;
    private bool _guardActive;
    private int _launchCount;

    // pid -> nickname shown for that client. Written by launch workers and
    // the nick-lookup thread, read by the UI timer — guard with _nickLock.
    private readonly Dictionary<int, string> _nickByPid =
        new Dictionary<int, string>();
    // pid -> expanded (details visible) in the client list
    private readonly HashSet<int> _expandedPids = new HashSet<int>();
    // true while the "Launch All" batch is running
    private bool _batchRunning;

    private readonly Label _countLabel = new Label();
    private readonly Label _guardLabel = new Label();
    private readonly Label _versionLabel = new Label();
    private readonly ComboBox _accountPicker = new ComboBox();
    private readonly ListView _clientList = new ListView();
    private readonly TextBox _log = new TextBox();
    private readonly Button _launchButton = new Button();
    private readonly Button _launchAllButton = new Button();
    private readonly Button _stopButton = new Button();
    private readonly Button _closeOneButton = new Button();
    private readonly Button _accountsButton = new Button();
    private readonly Button _settingsButton = new Button();
    private readonly CheckBox _topMost = new CheckBox();
    private readonly LinkLabel _playerLink = new LinkLabel();
    private readonly Panel _topBar = new Panel();
    private readonly ContextMenu _rowMenu = new ContextMenu();
    private readonly System.Windows.Forms.Timer _timer =
        new System.Windows.Forms.Timer();

    private static readonly Color BackColorDark = Color.FromArgb(14, 16, 22);
    private static readonly Color PanelColor = Color.FromArgb(26, 30, 40);
    private static readonly Color PanelElevated = Color.FromArgb(34, 39, 52);
    private static readonly Color AccentColor = Color.FromArgb(56, 152, 255);
    private static readonly Color AccentColor2 = Color.FromArgb(110, 188, 255);
    private static readonly Color TextColor = Color.FromArgb(236, 239, 246);
    private static readonly Color MutedColor = Color.FromArgb(138, 146, 164);
    private static readonly Color GoodColor = Color.FromArgb(72, 210, 140);
    private static readonly Color BadColor = Color.FromArgb(240, 110, 120);
    private static readonly Color BorderColor = Color.FromArgb(46, 52, 66);

    public ControllerForm()
    {
        Text = "MultiRoblox " + VersionText();
        try
        {
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        }
        catch
        {
        }
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(720, 660);
        MinimumSize = new Size(560, 480);
        BackColor = BackColorDark;
        ForeColor = TextColor;
        Font = new Font("Segoe UI", 9.25f);
        DoubleBuffered = true;

        BuildTopBar();

        _clientList.View = View.Details;
        _clientList.FullRowSelect = true;
        _clientList.HeaderStyle = ColumnHeaderStyle.Nonclickable;
        _clientList.Dock = DockStyle.Fill;
        _clientList.BackColor = BackColorDark;
        _clientList.ForeColor = TextColor;
        _clientList.BorderStyle = BorderStyle.None;
        _clientList.Font = new Font("Segoe UI", 9.5f);
        _clientList.OwnerDraw = true;
        _clientList.DrawColumnHeader += OnDrawColumnHeader;
        _clientList.DrawItem += OnDrawItem;
        _clientList.DrawSubItem += OnDrawSubItem;
        _clientList.Columns.Add("", 30);
        _clientList.Columns.Add("Account", 250);
        _clientList.Columns.Add("PID", 70);
        _clientList.Columns.Add("Type", 80);
        _clientList.Columns.Add("Uptime", 90);
        _clientList.MouseDoubleClick += OnListDoubleClick;
        _clientList.MouseDown += OnListMouseDown;

        // Layout: WinForms docks in REVERSE z-order (last added wins its
        // edge first). Add order: Fill content, Bottom controls, Top bar.
        Panel listPad = new Panel();
        listPad.Dock = DockStyle.Fill;
        listPad.BackColor = BackColorDark;
        listPad.Padding = new Padding(16, 12, 16, 8);
        _clientList.Parent = listPad;
        listPad.Controls.Add(_clientList);
        Controls.Add(listPad);

        _log.Multiline = true;
        _log.ReadOnly = true;
        _log.ScrollBars = ScrollBars.Vertical;
        _log.BorderStyle = BorderStyle.None;
        _log.Dock = DockStyle.Bottom;
        _log.Height = 84;
        _log.BackColor = Color.FromArgb(10, 12, 16);
        _log.ForeColor = Color.FromArgb(130, 210, 170);
        _log.Font = new Font("Consolas", 8.5f);
        Controls.Add(_log);
        _log.BringToFront();

        _playerLink.AutoSize = false;
        _playerLink.Height = 28;
        _playerLink.Dock = DockStyle.Bottom;
        _playerLink.LinkColor = AccentColor2;
        _playerLink.ActiveLinkColor = AccentColor;
        _playerLink.VisitedLinkColor = AccentColor2;
        _playerLink.LinkBehavior = LinkBehavior.HoverUnderline;
        _playerLink.Font = new Font("Segoe UI", 8.75f);
        _playerLink.Padding = new Padding(16, 6, 4, 0);
        _playerLink.BackColor = BackColorDark;
        _playerLink.LinkClicked += OnPlayerLinkClick;
        Controls.Add(_playerLink);
        _playerLink.BringToFront();

        Controls.Add(_topBar);
        // Dock layout is applied from the END of the Controls collection
        // backwards, so the top bar must be LAST in the collection —
        // SendToBack does that — to claim the top edge before the Fill
        // panel takes the rest. BringToFront here would make it dock last
        // and the list would cover it.
        _topBar.SendToBack();

        _rowMenu.MenuItems.Add("Close this client", OnCloseRow);
        _rowMenu.MenuItems.Add("Join private server…", OnJoinPrivateRow);
        _rowMenu.MenuItems.Add("-");
        _rowMenu.MenuItems.Add("Copy nickname", OnCopyRowNick);
        _clientList.ContextMenu = _rowMenu;

        _timer.Interval = 1000;
        _timer.Tick += OnTimerTick;
        _timer.Start();

        Load += OnLoad;
        FormClosing += OnClosing;
    }

    // ----- Top bar (title + launch controls) ---------------------------

    private void BuildTopBar()
    {
        _topBar.Dock = DockStyle.Top;
        _topBar.Height = 132;
        _topBar.BackColor = Color.FromArgb(18, 22, 32);
        _topBar.Paint += OnTopBarPaint;
        // Added to Controls by the constructor AFTER the Fill/Bottom
        // panels, then brought to front — that puts it at the FRONT of the
        // z-order, which docks LAST and keeps the top edge for itself.

        Label title = new Label();
        title.Text = "MultiRoblox";
        title.Font = new Font("Segoe UI", 17f, FontStyle.Bold);
        title.ForeColor = TextColor;
        title.AutoSize = true;
        title.Location = new Point(24, 14);
        title.BackColor = Color.Transparent;
        _topBar.Controls.Add(title);

        _versionLabel.Text = VersionText();
        _versionLabel.AutoSize = true;
        _versionLabel.ForeColor = AccentColor2;
        _versionLabel.Font = new Font("Segoe UI Semibold", 8.5f);
        _versionLabel.BackColor = Color.FromArgb(32, 56, 152, 255);
        _versionLabel.Padding = new Padding(8, 3, 8, 3);
        _topBar.Controls.Add(_versionLabel);

        _countLabel.Text = "0 clients";
        _countLabel.AutoSize = true;
        _countLabel.Font = new Font("Segoe UI Semibold", 9f);
        _countLabel.ForeColor = MutedColor;
        _countLabel.BackColor = PanelColor;
        _countLabel.Padding = new Padding(10, 6, 10, 6);
        _topBar.Controls.Add(_countLabel);

        _guardLabel.Text = "Lock: …";
        _guardLabel.AutoSize = true;
        _guardLabel.Font = new Font("Segoe UI Semibold", 9f);
        _guardLabel.ForeColor = MutedColor;
        _guardLabel.BackColor = PanelColor;
        _guardLabel.Padding = new Padding(10, 6, 10, 6);
        _topBar.Controls.Add(_guardLabel);

        _accountsButton.Text = "Accounts";
        _accountsButton.Size = new Size(88, 30);
        _accountsButton.FlatStyle = FlatStyle.Flat;
        _accountsButton.FlatAppearance.BorderSize = 1;
        _accountsButton.FlatAppearance.BorderColor = BorderColor;
        _accountsButton.FlatAppearance.MouseOverBackColor = PanelElevated;
        _accountsButton.BackColor = PanelColor;
        _accountsButton.ForeColor = TextColor;
        _accountsButton.Font = new Font("Segoe UI Semibold", 9f);
        _accountsButton.Cursor = Cursors.Hand;
        _accountsButton.Click += OnAccountsClick;
        _topBar.Controls.Add(_accountsButton);

        _settingsButton.Text = "Settings";
        _settingsButton.Size = new Size(88, 30);
        _settingsButton.FlatStyle = FlatStyle.Flat;
        _settingsButton.FlatAppearance.BorderSize = 1;
        _settingsButton.FlatAppearance.BorderColor = BorderColor;
        _settingsButton.FlatAppearance.MouseOverBackColor = PanelElevated;
        _settingsButton.BackColor = PanelColor;
        _settingsButton.ForeColor = TextColor;
        _settingsButton.Font = new Font("Segoe UI Semibold", 9f);
        _settingsButton.Cursor = Cursors.Hand;
        _settingsButton.Click += OnSettingsClick;
        _topBar.Controls.Add(_settingsButton);

        _accountPicker.DropDownStyle = ComboBoxStyle.DropDownList;
        _accountPicker.Font = new Font("Segoe UI", 9.5f);
        _accountPicker.BackColor = PanelColor;
        _accountPicker.ForeColor = TextColor;
        _accountPicker.FlatStyle = FlatStyle.Flat;
        _topBar.Controls.Add(_accountPicker);

        _launchButton.Text = "Launch";
        _launchButton.Size = new Size(110, 34);
        _launchButton.FlatStyle = FlatStyle.Flat;
        _launchButton.FlatAppearance.BorderSize = 0;
        _launchButton.FlatAppearance.MouseOverBackColor = AccentColor2;
        _launchButton.FlatAppearance.MouseDownBackColor =
            Color.FromArgb(40, 130, 230);
        _launchButton.BackColor = AccentColor;
        _launchButton.ForeColor = Color.White;
        _launchButton.Font = new Font("Segoe UI Semibold", 10.5f);
        _launchButton.Cursor = Cursors.Hand;
        _launchButton.Click += OnLaunchClick;
        _topBar.Controls.Add(_launchButton);

        _launchAllButton.Text = "Launch All";
        _launchAllButton.Size = new Size(96, 34);
        _launchAllButton.FlatStyle = FlatStyle.Flat;
        _launchAllButton.FlatAppearance.BorderSize = 1;
        _launchAllButton.FlatAppearance.BorderColor = BorderColor;
        _launchAllButton.FlatAppearance.MouseOverBackColor = PanelElevated;
        _launchAllButton.BackColor = PanelColor;
        _launchAllButton.ForeColor = TextColor;
        _launchAllButton.Font = new Font("Segoe UI Semibold", 9.5f);
        _launchAllButton.Cursor = Cursors.Hand;
        _launchAllButton.Click += OnLaunchAllClick;
        _topBar.Controls.Add(_launchAllButton);

        _stopButton.Text = "Stop All";
        _stopButton.Size = new Size(96, 34);
        _stopButton.FlatStyle = FlatStyle.Flat;
        _stopButton.FlatAppearance.BorderSize = 1;
        _stopButton.FlatAppearance.BorderColor = Color.FromArgb(90, 240, 110, 120);
        _stopButton.FlatAppearance.MouseOverBackColor =
            Color.FromArgb(36, 240, 110, 120);
        _stopButton.BackColor = Color.FromArgb(30, 22, 26);
        _stopButton.ForeColor = Color.FromArgb(250, 150, 160);
        _stopButton.Font = new Font("Segoe UI Semibold", 9.5f);
        _stopButton.Cursor = Cursors.Hand;
        _stopButton.Click += OnStopClick;
        _topBar.Controls.Add(_stopButton);

        _closeOneButton.Text = "Close";
        _closeOneButton.Size = new Size(80, 34);
        _closeOneButton.FlatStyle = FlatStyle.Flat;
        _closeOneButton.FlatAppearance.BorderSize = 1;
        _closeOneButton.FlatAppearance.BorderColor = BorderColor;
        _closeOneButton.FlatAppearance.MouseOverBackColor = PanelElevated;
        _closeOneButton.BackColor = PanelColor;
        _closeOneButton.ForeColor = TextColor;
        _closeOneButton.Font = new Font("Segoe UI Semibold", 9.5f);
        _closeOneButton.Cursor = Cursors.Hand;
        _closeOneButton.Click += OnCloseOneClick;
        _topBar.Controls.Add(_closeOneButton);

        _topMost.Text = "  Keep on top";
        _topMost.AutoSize = true;
        _topMost.ForeColor = MutedColor;
        _topMost.Font = new Font("Segoe UI", 9f);
        _topMost.CheckedChanged += OnTopMostChanged;
        _topBar.Controls.Add(_topMost);

        _topBar.Resize += OnTopBarResize;
        OnTopBarResize(null, EventArgs.Empty);
    }

    private void OnTopBarResize(object sender, EventArgs e)
    {
        int right = _topBar.Width - 24;
        int row2y = 60, row3y = 98;

        _versionLabel.Left = right - _versionLabel.Width;
        _versionLabel.Top = 18;

        _settingsButton.Location = new Point(right - _settingsButton.Width, 16);
        _accountsButton.Location = new Point(
            _settingsButton.Left - _accountsButton.Width - 8, 16);

        int x = right;
        x -= _closeOneButton.Width; _closeOneButton.Location = new Point(x, row3y); x -= 8;
        x -= _stopButton.Width; _stopButton.Location = new Point(x, row3y); x -= 8;
        x -= _launchAllButton.Width; _launchAllButton.Location = new Point(x, row3y); x -= 8;
        x -= _launchButton.Width; _launchButton.Location = new Point(x, row3y - 2);
        _accountPicker.SetBounds(24, row3y + 2, Math.Max(160, x - 32), 30);

        _countLabel.Location = new Point(24, row2y);
        _guardLabel.Location = new Point(_countLabel.Right + 8, row2y);
        _topMost.Location = new Point(_guardLabel.Right + 16, row2y + 5);
    }

    private void OnTopBarPaint(object sender, PaintEventArgs e)
    {
        Rectangle r = _topBar.ClientRectangle;
        using (LinearGradientBrush brush = new LinearGradientBrush(
            r,
            Color.FromArgb(20, 25, 38),
            Color.FromArgb(14, 16, 22),
            LinearGradientMode.Vertical))
        {
            e.Graphics.FillRectangle(brush, r);
        }
        using (Pen pen = new Pen(Color.FromArgb(36, 56, 152, 255), 2f))
        {
            e.Graphics.DrawLine(pen, 0, r.Bottom - 1, r.Right, r.Bottom - 1);
        }
    }

    // ----- List drawing --------------------------------------------------

    private void OnDrawColumnHeader(object sender, DrawListViewColumnHeaderEventArgs e)
    {
        using (SolidBrush bg = new SolidBrush(BackColorDark))
            e.Graphics.FillRectangle(bg, e.Bounds);
        TextRenderer.DrawText(
            e.Graphics, e.Header.Text,
            new Font("Segoe UI Semibold", 8f),
            e.Bounds, MutedColor,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter
                | TextFormatFlags.LeftAndRightPadding);
    }

    private void OnDrawItem(object sender, DrawListViewItemEventArgs e)
    {
        e.DrawDefault = false;
    }

    private void OnDrawSubItem(object sender, DrawListViewSubItemEventArgs e)
    {
        ListViewItem item = e.Item;
        bool detail = item.SubItems[0].Text.StartsWith("└");
        Color row = detail ? Color.FromArgb(20, 24, 32)
            : (e.ItemIndex % 2 == 0 ? PanelColor : PanelElevated);
        using (SolidBrush bg = new SolidBrush(row))
            e.Graphics.FillRectangle(bg, e.Bounds);

        Color ink = TextColor;
        if (e.ColumnIndex == 0 && !detail)
            ink = AccentColor2;
        else if (detail || e.ColumnIndex == 2)
            ink = MutedColor;
        if (detail && e.ColumnIndex == 0)
            ink = MutedColor;

        Font f = detail ? new Font("Consolas", 8.25f) : _clientList.Font;
        TextRenderer.DrawText(
            e.Graphics, e.SubItem.Text, f, e.Bounds, ink,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter
                | TextFormatFlags.LeftAndRightPadding
                | TextFormatFlags.EndEllipsis);
        if (detail) f.Dispose();
    }

    private void OnListMouseDown(object sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Right)
            return;
        ListViewHitTestInfo hit = _clientList.HitTest(e.Location);
        if (hit.Item == null)
        {
            _rowMenu.MenuItems[0].Enabled = false;
            _rowMenu.MenuItems[2].Enabled = false;
        }
        else
        {
            hit.Item.Selected = true;
            bool detail = hit.Item.SubItems[0].Text.StartsWith("└");
            _rowMenu.MenuItems[0].Enabled = !detail;
            _rowMenu.MenuItems[1].Enabled = !detail;
            _rowMenu.MenuItems[3].Enabled = !detail;
        }
    }

    private void OnListDoubleClick(object sender, MouseEventArgs e)
    {
        ListViewHitTestInfo hit = _clientList.HitTest(e.Location);
        if (hit.Item == null)
            return;
        string tag = hit.Item.SubItems[0].Text;
        if (tag.StartsWith("└"))
            return;
        int pid;
        if (!int.TryParse(hit.Item.SubItems[2].Text, out pid))
            return;
        if (_expandedPids.Contains(pid))
            _expandedPids.Remove(pid);
        else
            _expandedPids.Add(pid);
        RefreshStatus();
    }

    private void OnCloseRow(object sender, EventArgs e)
    {
        if (_clientList.SelectedItems.Count == 0)
            return;
        int pid;
        if (!int.TryParse(_clientList.SelectedItems[0].SubItems[2].Text, out pid))
            return;
        CloseClient(pid);
    }

    private void OnCopyRowNick(object sender, EventArgs e)
    {
        if (_clientList.SelectedItems.Count == 0)
            return;
        string nick = _clientList.SelectedItems[0].SubItems[1].Text;
        if (!string.IsNullOrEmpty(nick))
            Clipboard.SetText(nick);
    }

    private void OnJoinPrivateRow(object sender, EventArgs e)
    {
        if (_clientList.SelectedItems.Count == 0)
            return;
        int pid;
        if (!int.TryParse(_clientList.SelectedItems[0].SubItems[2].Text, out pid))
            return;

        // Default suggestion: the private link stored on the account that
        // owns this client, if we know it.
        string nick = _clientList.SelectedItems[0].SubItems[1].Text;
        string clientNick;
        lock (_nickLock) { _nickByPid.TryGetValue(pid, out clientNick); }
        string suggest = "";
        foreach (Account a in Store.LoadAccounts())
        {
            if (!string.IsNullOrEmpty(a.PrivateLink)
                && (a.DisplayName() == nick || a.DisplayName() == clientNick))
            {
                suggest = a.PrivateLink;
                break;
            }
        }

        string link = InputBox.Show(this, "Join private server",
            "Private server link (roblox.com/share?code=…):", suggest);
        if (string.IsNullOrWhiteSpace(link))
            return;
        JoinPrivateServer(pid, link.Trim());
    }

    // Tell one running client (by pid) to join a private server. Handles
    // both share links (?code=…) and plain placeIds — a share code needs a
    // short API call to resolve to a place id first.
    private void JoinPrivateServer(int pid, string link)
    {
        try
        {
            Process p = Process.GetProcessById(pid);
            if (p == null || p.HasExited)
            {
                AppendLog("Client " + pid + " is no longer running.");
                return;
            }
        }
        catch
        {
            AppendLog("Client " + pid + " is no longer running.");
            return;
        }
        SendPrivateJoin(pid, link);
    }

    // Translate a private-server link into the client's own deep-link
    // protocol and start the player exe with it. Two link shapes exist:
    // 1. …/games/<placeId>/…?privateServerLinkCode=<code>  (direct)
    // 2. https://www.roblox.com/share?code=<shareCode>&type=Server
    //    — handed to the client as roblox://navigation/share_links?code=…;
    //    the client resolves it the same way the official ro.blox.com
    //    redirect does.
    private void SendPrivateJoin(int pid, string link)
    {
        Match direct = Regex.Match(link,
            @"games/(\d+)[^?]*\?(?:[^#]*&)?privateServerLinkCode=([A-Za-z0-9]+)",
            RegexOptions.IgnoreCase);
        Match share = Regex.Match(link, @"[?&]code=([A-Za-z0-9]+)",
            RegexOptions.IgnoreCase);

        if (!direct.Success && !share.Success)
        {
            AppendLog("Unrecognized link. Use a share?code=… link or a "
                + "games/…?privateServerLinkCode=… link.");
            return;
        }

        string player = ResolvePlayerPath();
        if (player == null)
        {
            AppendLog("Cannot join: Roblox player not found.");
            return;
        }

        string args;
        if (direct.Success)
        {
            args = "roblox://experiences/start?placeId=" + direct.Groups[1].Value
                + "&accessCode=" + direct.Groups[2].Value + "&linkType=127";
        }
        else
        {
            args = "roblox://navigation/share_links?code=" + share.Groups[1].Value
                + "&type=Server";
        }

        try
        {
            ProcessStartInfo info = new ProcessStartInfo();
            info.FileName = player;
            info.Arguments = args;
            info.UseShellExecute = false;
            Process.Start(info);
            AppendLog("Sent private server join to client " + pid + ".");
        }
        catch (Exception ex)
        {
            AppendLog("Join failed: " + ex.Message);
        }
    }

    // ----- Lifecycle ------------------------------------------------------

    private void OnLoad(object sender, EventArgs e)
    {
        var settings = Store.LoadSettings();
        TopMost = Store.GetBool(settings, "topMost", false);
        _topMost.Checked = TopMost;
        if (Store.GetBool(settings, "hideLog", false))
            _log.Visible = false;

        if (EventNameHeldByRoblox())
        {
            int closed = StopAllPlayers();
            if (closed > 0)
                AppendLog("Closed " + closed
                    + " already-open Roblox window(s) so multi-instance can start.");
        }

        EnsureGuard(true);
        RefreshAccountPicker();
        RefreshStatus();
        RefreshPlayerLink();
        string player = ResolvePlayerPath();
        if (player != null)
            AppendLog("Roblox player: " + player);
        else
        {
            AppendLog("Roblox player not found. Click the path below to choose "
                + "RobloxPlayerBeta.exe.");
            PromptForPlayerPath(false);
        }
        AppendLog("Ready. Pick an account (or Saved login) and press Launch.");

        StartUpdateCheck();
    }

    private void OnPlayerLinkClick(object sender, LinkLabelLinkClickedEventArgs e)
    {
        PromptForPlayerPath(true);
    }

    private void RefreshPlayerLink()
    {
        string saved = LoadSavedPlayerPath();
        string resolved = ResolvePlayerPath();
        if (!string.IsNullOrEmpty(resolved))
        {
            _playerLink.Text = "Roblox: " + ShortPath(resolved);
            if (!string.IsNullOrEmpty(saved)
                && string.Equals(saved, resolved, StringComparison.OrdinalIgnoreCase))
                _playerLink.Text += "  (your path)";
        }
        else
            _playerLink.Text = "Roblox: not found — click to choose RobloxPlayerBeta.exe";
    }

    private static string ShortPath(string path)
    {
        if (path.Length <= 58) return path;
        return "..." + path.Substring(path.Length - 55);
    }

    private void PromptForPlayerPath(bool alwaysShowDialog)
    {
        string current = ResolvePlayerPath();
        if (!alwaysShowDialog && current != null)
            return;

        using (OpenFileDialog dlg = new OpenFileDialog())
        {
            dlg.Title = "Choose RobloxPlayerBeta.exe";
            dlg.Filter = "Roblox player (RobloxPlayerBeta.exe)|RobloxPlayerBeta.exe|All files|*.*";
            dlg.CheckFileExists = true;
            dlg.Multiselect = false;
            if (!string.IsNullOrEmpty(current))
                dlg.InitialDirectory = Path.GetDirectoryName(current);
            else
            {
                string guess = Path.Combine(
                    Environment.GetFolderPath(
                        Environment.SpecialFolder.LocalApplicationData),
                    "Roblox\\Versions");
                if (Directory.Exists(guess))
                    dlg.InitialDirectory = guess;
            }

            if (dlg.ShowDialog(this) != DialogResult.OK)
                return;

            string rejectReason;
            if (!ValidatePlayerExe(dlg.FileName, out rejectReason))
            {
                MessageBox.Show(this, rejectReason, "MultiRoblox",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            SavePlayerPath(dlg.FileName);
            RefreshPlayerLink();
            AppendLog("Saved Roblox player path: " + dlg.FileName);
        }
    }

    private void OnTopMostChanged(object sender, EventArgs e)
    {
        TopMost = _topMost.Checked;
        var settings = Store.LoadSettings();
        settings["topMost"] = _topMost.Checked ? "1" : "0";
        Store.SaveSettings(settings);
    }

    private void OnSettingsClick(object sender, EventArgs e)
    {
        using (SettingsForm dlg = new SettingsForm())
        {
            if (dlg.ShowDialog(this) == DialogResult.OK)
                AppendLog("Settings saved.");
        }
    }

    private void OnAccountsClick(object sender, EventArgs e)
    {
        using (AccountsForm dlg = new AccountsForm())
        {
            dlg.LaunchSelectedAccounts = delegate (
                List<Account> picked, string privateLink)
            {
                return LaunchAccountsSafe(picked, privateLink);
            };
            dlg.ShowDialog(this);
        }
        RefreshAccountPicker();
    }

    // UI-thread wrapper: validates and hands off to the batch launcher.
    private bool LaunchAccountsSafe(List<Account> picked, string privateLink)
    {
        if (picked == null || picked.Count == 0)
            return false;
        LaunchAccounts(picked, privateLink);
        return true;
    }

    private void RefreshAccountPicker()
    {
        _accountPicker.Items.Clear();
        _accountPicker.Items.Add("Saved login (default)");
        foreach (Account a in Store.LoadAccounts())
            _accountPicker.Items.Add(a);
        _accountPicker.Items.Add("Blank login screen");
        if (_accountPicker.SelectedIndex < 0)
            _accountPicker.SelectedIndex = 0;
    }

    // ----- Version & auto-update ---------------------------------------

    private const string UpdateRepo = "AlmazIsDev/MultiRoblox";

    private static Version CurrentVersion()
    {
        return typeof(ControllerForm).Assembly.GetName().Version;
    }

    private static string VersionText()
    {
        Version v = CurrentVersion();
        if (v.Major == 0 && v.Minor == 0)
            return "dev";
        return "v" + v.Major + "." + v.Minor + "." + v.Build;
    }

    private void StartUpdateCheck()
    {
        try
        {
            string old = Application.ExecutablePath + ".old";
            if (File.Exists(old)) File.Delete(old);
        }
        catch
        {
        }

        Thread checker = new Thread(delegate ()
        {
            try
            {
                CheckAndInstallUpdate();
            }
            catch (Exception ex)
            {
                AppendLog("Update check failed: " + ex.Message);
            }
        });
        checker.IsBackground = true;
        checker.Start();
    }

    private void CheckAndInstallUpdate()
    {
        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;

        string json;
        using (WebClient web = new WebClient())
        {
            web.Headers.Add("User-Agent", "MultiRoblox");
            web.Headers.Add("Accept", "application/vnd.github+json");
            json = web.DownloadString(
                "https://api.github.com/repos/" + UpdateRepo + "/releases/latest");
        }

        Match tagMatch = Regex.Match(json,
            "\"tag_name\"\\s*:\\s*\"v(\\d+)\\.(\\d+)\\.(\\d+)\"");
        if (!tagMatch.Success)
            return;

        Version latest = new Version(
            int.Parse(tagMatch.Groups[1].Value),
            int.Parse(tagMatch.Groups[2].Value),
            int.Parse(tagMatch.Groups[3].Value));
        Version current = CurrentVersion();

        if (current.Major == 0 || latest <= current)
            return;

        AppendLog("Update v" + latest.Major + "." + latest.Minor + "."
            + latest.Build + " found. Downloading...");

        string exe = Application.ExecutablePath;
        string fresh = exe + ".new";
        string url = "https://github.com/" + UpdateRepo
            + "/releases/latest/download/MultiRoblox.exe";
        using (WebClient web = new WebClient())
        {
            web.Headers.Add("User-Agent", "MultiRoblox");
            web.DownloadFile(url, fresh);
        }

        if (!LooksLikeWindowsExe(fresh))
        {
            long bytes = File.Exists(fresh)
                ? new FileInfo(fresh).Length : 0;
            try { File.Delete(fresh); } catch { }
            AppendLog("Update download looked wrong (" + bytes
                + " bytes); keeping current version.");
            return;
        }

        string old = exe + ".old";
        try { if (File.Exists(old)) File.Delete(old); } catch { }
        File.Move(exe, old);
        try
        {
            File.Move(fresh, exe);
        }
        catch
        {
            File.Move(old, exe);
            throw;
        }

        AppendLog("Updated to v" + latest.Major + "." + latest.Minor + "."
            + latest.Build + ". It will run the next time you open MultiRoblox.");
    }

    private static bool LooksLikeWindowsExe(string path)
    {
        try
        {
            FileInfo info = new FileInfo(path);
            if (!info.Exists || info.Length < 8192)
                return false;
            using (FileStream fs = File.OpenRead(path))
            {
                if (fs.Length < 2)
                    return false;
                int b0 = fs.ReadByte();
                int b1 = fs.ReadByte();
                return b0 == 0x4D && b1 == 0x5A;
            }
        }
        catch
        {
            return false;
        }
    }

    // ----- Singleton guard ----------------------------------------------

    private void EnsureGuard(bool allowStopRoblox)
    {
        if (_guardActive && GuardStillOurs())
            return;

        ReleaseGuardHandles();

        if (allowStopRoblox && EventNameHeldByRoblox())
        {
            int closed = StopAllPlayers();
            if (closed > 0)
                AppendLog("Freed singleton lock by closing " + closed
                    + " Roblox client(s).");
            Thread.Sleep(500);
        }

        try
        {
            bool a, b;
            _singletonMutex = CreateSharedMutex("ROBLOX_singletonMutex", out a);
            _singletonEventBlocker =
                CreateSharedMutex("ROBLOX_singletonEvent", out b);

            if (EventNameHeldByRoblox())
            {
                ReleaseGuardHandles();
                _guardActive = false;
                AppendLog("Could not take multi-instance lock. Close every "
                    + "Roblox window, then press Launch again.");
                return;
            }

            _guardActive = true;
            AppendLog("Multi-instance lock held.");
        }
        catch (Exception ex)
        {
            ReleaseGuardHandles();
            _guardActive = false;
            AppendLog("Guard error: " + ex.Message);
            AppendLog("Close every Roblox window, then press Launch again.");
        }
    }

    private void ReleaseGuardHandles()
    {
        try { if (_singletonMutex != null) _singletonMutex.Dispose(); }
        catch { }
        try { if (_singletonEventBlocker != null) _singletonEventBlocker.Dispose(); }
        catch { }
        _singletonMutex = null;
        _singletonEventBlocker = null;
        _guardActive = false;
    }

    private static bool EventNameHeldByRoblox()
    {
        try
        {
            using (EventWaitHandle.OpenExisting("ROBLOX_singletonEvent"))
                return true;
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            return false;
        }
        catch
        {
            return false;
        }
    }

    private bool GuardStillOurs()
    {
        if (_singletonMutex == null || _singletonEventBlocker == null)
            return false;
        return !EventNameHeldByRoblox();
    }

    private static Mutex CreateSharedMutex(string name, out bool created)
    {
        MutexSecurity security = new MutexSecurity();
        SecurityIdentifier everyone =
            new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        security.AddAccessRule(new MutexAccessRule(
            everyone, MutexRights.FullControl, AccessControlType.Allow));
        return new Mutex(true, name, out created, security);
    }

    // ----- Launching ------------------------------------------------------

    private Account SelectedAccount()
    {
        if (_accountPicker.SelectedIndex <= 0
            || _accountPicker.SelectedIndex == _accountPicker.Items.Count - 1)
            return null;
        return _accountPicker.SelectedItem as Account;
    }

    private void OnLaunchClick(object sender, EventArgs e)
    {
        LaunchSelected();
    }

    private void LaunchSelected()
    {
        EnsureGuard(CountPlayers() == 0);
        if (!_guardActive)
        {
            AppendLog("Launch blocked: multi-instance lock is not held.");
            return;
        }

        Account account = SelectedAccount();
        // blank login screen choice = last item and no account
        bool blank = _accountPicker.SelectedIndex == _accountPicker.Items.Count - 1;
        bool freshLogin = !blank && account == null
            && (_launchCount >= 1 || CountPlayers() >= 1);

        _launchCount++;
        SetLaunchUi(true);
        int wantedIndex = _accountPicker.SelectedIndex;

        Thread worker = new Thread(delegate ()
        {
            try
            {
                if (account != null)
                {
                    int ignoredPid;
                    LaunchWithAccount(account, null, out ignoredPid);
                }
                else
                {
                    LaunchOneInstance(freshLogin);
                }
            }
            finally
            {
                BeginInvoke((MethodInvoker)delegate
                {
                    SetLaunchUi(false);
                    if (wantedIndex >= 0 && wantedIndex < _accountPicker.Items.Count)
                        _accountPicker.SelectedIndex = wantedIndex;
                    RefreshStatus();
                });
            }
        });
        worker.IsBackground = true;
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
    }

    private void OnLaunchAllClick(object sender, EventArgs e)
    {
        if (_batchRunning)
            return;
        List<Account> accounts = Store.LoadAccounts();
        if (accounts.Count == 0)
        {
            AppendLog("Launch All: no accounts. Open Accounts and add some.");
            return;
        }
        LaunchAccounts(accounts, null);
    }

    // Launch a batch of accounts (Launch All, or a user-picked selection
    // from the Accounts dialog). privateLink is optional: when set, every
    // client is sent into that private server right after its window
    // appears.
    internal void LaunchAccounts(List<Account> accounts, string privateLink)
    {
        if (_batchRunning || accounts.Count == 0)
            return;
        EnsureGuard(CountPlayers() == 0);
        if (!_guardActive)
        {
            AppendLog("Launch blocked: multi-instance lock is not held.");
            return;
        }
        _batchRunning = true;
        SetLaunchUi(true);
        int delay = Store.GetInt(Store.LoadSettings(), "launchDelay", 4);

        Thread worker = new Thread(delegate ()
        {
            try
            {
                foreach (Account a in accounts)
                {
                    int newPid;
                    LaunchWithAccount(a, privateLink, out newPid);
                    Thread.Sleep(Math.Max(1, delay) * 1000);
                }
            }
            finally
            {
                BeginInvoke((MethodInvoker)delegate
                {
                    _batchRunning = false;
                    SetLaunchUi(false);
                    RefreshStatus();
                });
            }
        });
        worker.IsBackground = true;
        worker.Start();
    }

    private void SetLaunchUi(bool busy)
    {
        _launchButton.Enabled = !busy;
        _launchAllButton.Enabled = !busy;
        _accountPicker.Enabled = !busy;
        _launchButton.Text = busy ? "Launching..." : "Launch";
    }

    private static string CookiePath()
    {
        return Path.Combine(
            Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData),
            "Roblox\\LocalStorage\\RobloxCookies.dat");
    }

    // Launch one client for a stored account. Sign-in strategies, best first:
    // 1. captured RobloxCookies.dat snapshot -> swap it in;
    // 2. raw .ROBLOSECURITY cookie -> build a RobloxCookies.dat around it;
    // 3. login+password -> hide cookies (blank login window) and auto-type.
    // In every case the real RobloxCookies.dat is hidden first, so the
    // client can never silently fall back to the saved login.
    private void LaunchWithAccount(Account account, string privateLink,
        out int launchedPid)
    {
        launchedPid = 0;
        string player = ResolvePlayerPath();
        if (player == null)
        {
            BeginInvoke((MethodInvoker)delegate
            {
                AppendLog("Cannot launch: Roblox player not found.");
                PromptForPlayerPath(true);
            });
            return;
        }

        var existing = new HashSet<int>();
        foreach (Process p in Process.GetProcessesByName("RobloxPlayerBeta"))
            existing.Add(p.Id);

        string cookie = CookiePath();
        string held = cookie + ".mrhold";
        string snapshot = account.DatFile;
        bool usedSnapshot = !string.IsNullOrEmpty(snapshot) && File.Exists(snapshot);
        // Raw cookie, or password fallback: either way the saved login file
        // must be out of sight for this launch.
        bool hideOriginal = usedSnapshot
            || !string.IsNullOrEmpty(account.Cookie)
            || (!string.IsNullOrEmpty(account.Password)
                && Store.GetBool(Store.LoadSettings(), "autoType", true));
        bool heldOriginal = false;
        bool reported = false;

        try
        {
            // Hide the saved login so the new client cannot pick it up.
            try
            {
                if (File.Exists(held)) File.Delete(held);
                if (hideOriginal && File.Exists(cookie))
                {
                    File.Move(cookie, held);
                    heldOriginal = true;
                }
            }
            catch (Exception ex)
            {
                AppendLog("Could not hide the saved login (" + ex.Message
                    + "); the window may open with the saved account.");
            }

            if (usedSnapshot)
            {
                // Put this account's snapshot in place.
                try
                {
                    File.Copy(snapshot, cookie, true);
                }
                catch (Exception ex)
                {
                    AppendLog("Cookie swap failed (" + ex.Message
                        + "); opening a blank login window instead.");
                    usedSnapshot = false;
                }
            }
            else if (!string.IsNullOrEmpty(account.Cookie))
            {
                // Build a minimal RobloxCookies.dat from the raw cookie.
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(cookie));
                    File.WriteAllText(cookie, BuildCookieDat(account.Cookie));
                }
                catch (Exception ex)
                {
                    AppendLog("Could not write the account cookie ("
                        + ex.Message + "); opening a blank login window instead.");
                }
            }

            StartPlayer(player, Path.GetDirectoryName(player));

            if (usedSnapshot)
            {
                BeginInvoke((MethodInvoker)delegate
                {
                    AppendLog("Opening a window for " + account.DisplayName() + "...");
                });
            }
            else
            {
                BeginInvoke((MethodInvoker)delegate
                {
                    AppendLog("Opening a blank login window for "
                        + account.DisplayName() + "...");
                });
            }

            int newPid;
            if (WaitForNewWindow(existing, 60, out newPid))
            {
                lock (_nickLock) { _nickByPid[newPid] = account.DisplayName(); }
                launchedPid = newPid;
                reported = true;
                BeginInvoke((MethodInvoker)delegate
                {
                    RefreshStatus();
                });

                if (!usedSnapshot
                    && Store.GetBool(Store.LoadSettings(), "autoType", true)
                    && !string.IsNullOrEmpty(account.Password))
                {
                    Thread.Sleep(2000);
                    AutoTypeLogin(account.Login, account.Password);
                }

                // Batch join: send this fresh client into the shared
                // private server right after its window is up.
                if (!string.IsNullOrEmpty(privateLink))
                {
                    Thread.Sleep(2000);
                    SendPrivateJoin(newPid, privateLink);
                }
            }
            else
            {
                BeginInvoke((MethodInvoker)delegate
                {
                    AppendLog("New window is taking a while; sign in when it appears.");
                });
            }

            if (hideOriginal)
            {
                // Margin past the auth read, then restore the default cookie.
                // Roblox re-reads the cookie file a few seconds after its
                // window appears; restoring too early lets the new client
                // pick up the saved login instead of the account cookie.
                Thread.Sleep(8000);
            }
        }
        finally
        {
            if (heldOriginal)
            {
                try
                {
                    if (File.Exists(cookie)) File.Delete(cookie);
                    File.Move(held, cookie);
                }
                catch (Exception ex)
                {
                    AppendLog("Warning: could not restore your saved login file ("
                        + ex.Message + "). It is safe at " + held);
                }
            }
        }
    }

    // Launch with whatever login is currently saved in RobloxCookies.dat
    // (picker = "Saved login") or with the cookies hidden (picker =
    // "Blank login screen").
    private void LaunchOneInstance(bool freshLogin)
    {
        string player = ResolvePlayerPath();
        if (player == null)
        {
            BeginInvoke((MethodInvoker)delegate
            {
                AppendLog("Cannot launch: Roblox player not found.");
                PromptForPlayerPath(true);
            });
            return;
        }

        var existing = new HashSet<int>();
        foreach (Process p in Process.GetProcessesByName("RobloxPlayerBeta"))
            existing.Add(p.Id);

        string cookie = CookiePath();
        string held = cookie + ".mrhold";
        bool moved = false;

        try
        {
            if (freshLogin && File.Exists(cookie))
            {
                try
                {
                    if (File.Exists(held)) File.Delete(held);
                    File.Move(cookie, held);
                    moved = true;
                }
                catch (Exception ex)
                {
                    AppendLog("Could not open a logged-out window ("
                        + ex.Message + "). Opening normally instead.");
                }
            }

            StartPlayer(player, Path.GetDirectoryName(player));
            AppendLog(freshLogin
                ? "Opening a new window at the login screen..."
                : "Opened your Roblox window (saved account).");

            if (moved)
            {
                int newPid;
                if (WaitForNewWindow(existing, 60, out newPid))
                {
                    lock (_nickLock)
                    {
                        _nickByPid[newPid] = freshLogin
                            ? "New login #" + newPid
                            : "Saved login";
                    }
                    AppendLog("Login screen ready. Sign into another account.");
                    BeginInvoke((MethodInvoker)delegate { RefreshStatus(); });
                }
                else
                {
                    AppendLog("New window is taking a while; sign in when it appears.");
                }
                Thread.Sleep(3000);
            }
        }
        finally
        {
            if (moved)
            {
                try
                {
                    if (File.Exists(cookie)) File.Delete(cookie);
                    File.Move(held, cookie);
                }
                catch (Exception ex)
                {
                    AppendLog("Warning: could not restore your saved login file ("
                        + ex.Message + "). It is safe at " + held);
                }
            }
        }
    }

    // Roblox's cookie store is a JSON blob keyed by cookie name. A raw
    // .ROBLOSECURITY value converts into a valid RobloxCookies.dat.
    private static string BuildCookieDat(string roblosecurity)
    {
        return "{\"cookies\":[{\"name\":\".ROBLOSECURITY\",\"value\":\""
            + roblosecurity.Replace("\\", "\\\\").Replace("\"", "\\\"")
            + "\"}]}";
    }

    private void StartPlayer(string player, string playerDir)
    {
        try
        {
            ProcessStartInfo info = new ProcessStartInfo();
            info.FileName = player;
            info.Arguments = "-app";
            info.WorkingDirectory = playerDir;
            info.UseShellExecute = false;
            Process.Start(info);
        }
        catch (Exception ex)
        {
            AppendLog("Launch failed: " + ex.Message);
            try
            {
                ProcessStartInfo info = new ProcessStartInfo(player, "-app");
                info.WorkingDirectory = playerDir;
                info.UseShellExecute = true;
                Process.Start(info);
                AppendLog("Retried with shell launch.");
            }
            catch (Exception ex2)
            {
                AppendLog("Could not start Roblox: " + ex2.Message);
                LaunchStoreFallback();
            }
        }
    }

    // Types login, tab, password, enter into the fresh login window.
    // ponytail: SendKeys is brittle against Roblox UI changes; if it stops
    // landing, disable autoType in Settings and sign in by hand.
    private void AutoTypeLogin(string login, string password)
    {
        try
        {
            int pid;
            if (!FocusedRobloxPid(out pid))
                return;
            SetForegroundWindow(_focusedWindowHandle);
            Thread.Sleep(400);
            SendKeys.SendWait(login);
            SendKeys.SendWait("{TAB}");
            Thread.Sleep(150);
            SendKeys.SendWait(password);
            Thread.Sleep(150);
            SendKeys.SendWait("{ENTER}");
            AppendLog("Auto-typed the login for you.");
        }
        catch (Exception ex)
        {
            AppendLog("Auto-type failed (" + ex.Message + "); sign in by hand.");
        }
    }

    private IntPtr _focusedWindowHandle;

    private bool FocusedRobloxPid(out int pid)
    {
        foreach (Process p in Process.GetProcessesByName("RobloxPlayerBeta"))
        {
            try
            {
                p.Refresh();
                if (p.MainWindowHandle != IntPtr.Zero
                    && !string.IsNullOrEmpty(p.MainWindowTitle))
                {
                    pid = p.Id;
                    _focusedWindowHandle = p.MainWindowHandle;
                    return true;
                }
            }
            catch
            {
            }
        }
        pid = 0;
        return false;
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr PostMessage(IntPtr hWnd, int msg,
        IntPtr wParam, IntPtr lParam);

    private const int WmClose = 0x0010;

    private static bool WaitForNewWindow(
        HashSet<int> existing, int timeoutSeconds, out int newPid)
    {
        DateTime deadline = DateTime.Now.AddSeconds(timeoutSeconds);
        while (DateTime.Now < deadline)
        {
            foreach (Process p in Process.GetProcessesByName("RobloxPlayerBeta"))
            {
                if (existing.Contains(p.Id))
                    continue;
                try
                {
                    p.Refresh();
                    if (p.MainWindowHandle != IntPtr.Zero
                        && !string.IsNullOrEmpty(p.MainWindowTitle))
                    {
                        newPid = p.Id;
                        return true;
                    }
                }
                catch
                {
                }
            }
            Thread.Sleep(1000);
        }
        newPid = 0;
        return false;
    }

    private void LaunchStoreFallback()
    {
        try
        {
            const string storeAppId =
                "ROBLOXCorporation.RobloxGDK_55nm5eh3cm0pr!Game";
            ProcessStartInfo info = new ProcessStartInfo("explorer.exe",
                "shell:AppsFolder\\" + storeAppId);
            info.UseShellExecute = true;
            Process.Start(info);
            AppendLog("Started the Microsoft Store Roblox client.");
        }
        catch (Exception ex)
        {
            AppendLog("Could not launch Roblox. Install it from roblox.com. ("
                + ex.Message + ")");
        }
    }

    // ----- Roblox player path (saved + auto-detect) --------------------

    private const long MinPlayerBytes = 5L * 1024 * 1024;

    private static string LoadSavedPlayerPath()
    {
        try
        {
            string path = Path.Combine(Store.Dir, "player.txt");
            if (!File.Exists(path))
                return null;
            string value = File.ReadAllText(path).Trim();
            string ignored;
            if (ValidatePlayerExe(value, out ignored))
                return value;
        }
        catch
        {
        }
        return null;
    }

    private static void SavePlayerPath(string path)
    {
        try
        {
            Directory.CreateDirectory(Store.Dir);
            File.WriteAllText(Path.Combine(Store.Dir, "player.txt"), path.Trim());
        }
        catch
        {
        }
    }

    private static bool ValidatePlayerExe(string path, out string reason)
    {
        reason = null;
        if (string.IsNullOrWhiteSpace(path))
        {
            reason = "No file selected.";
            return false;
        }
        if (!File.Exists(path))
        {
            reason = "File does not exist:\n" + path;
            return false;
        }
        if (!path.EndsWith("RobloxPlayerBeta.exe", StringComparison.OrdinalIgnoreCase))
        {
            reason = "Please choose RobloxPlayerBeta.exe (the Roblox player), not "
                + "Roblox Studio or the installer.";
            return false;
        }
        try
        {
            long len = new FileInfo(path).Length;
            if (len < MinPlayerBytes)
            {
                reason = "That file looks too small to be a real Roblox player "
                    + "(" + len + " bytes). Pick the full RobloxPlayerBeta.exe "
                    + "inside a version-… folder under Roblox\\Versions.";
                return false;
            }
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            return false;
        }
        return true;
    }

    private static string ResolvePlayerPath()
    {
        string saved = LoadSavedPlayerPath();
        if (saved != null)
            return saved;

        string best = null;
        long bestSize = 0;
        foreach (string candidate in DiscoverPlayerCandidates())
        {
            string ignored;
            if (!ValidatePlayerExe(candidate, out ignored))
                continue;
            try
            {
                long size = new FileInfo(candidate).Length;
                if (size > bestSize)
                {
                    bestSize = size;
                    best = candidate;
                }
            }
            catch
            {
            }
        }
        return best;
    }

    private static IEnumerable<string> DiscoverPlayerCandidates()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Process proc in Process.GetProcessesByName("RobloxPlayerBeta"))
        {
            string path = SafePath(proc);
            if (path != null && seen.Add(path))
                yield return path;
        }

        string local = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData);
        string progFiles = Environment.GetFolderPath(
            Environment.SpecialFolder.ProgramFiles);
        string progFilesX86 = Environment.GetFolderPath(
            Environment.SpecialFolder.ProgramFilesX86);

        string[] versionRoots = {
            Path.Combine(local, "Roblox", "Versions"),
            Path.Combine(local, "Bloxstrap", "Roblox", "Versions"),
            Path.Combine(local, "Bloxstrap", "Versions"),
            Path.Combine(local, "Fishstrap", "Roblox", "Versions"),
            Path.Combine(local, "Fishstrap", "Versions"),
            Path.Combine(local, "Voidstrap", "Roblox", "Versions"),
            Path.Combine(local, "Voidstrap", "Versions"),
            Path.Combine(progFiles, "Roblox", "Versions"),
            Path.Combine(progFilesX86, "Roblox", "Versions"),
        };

        foreach (string root in versionRoots)
        {
            foreach (string path in FindPlayersUnder(root))
            {
                if (seen.Add(path))
                    yield return path;
            }
        }

        foreach (string path in ReadPlayerPathsFromJson(
            Path.Combine(local, "Bloxstrap", "Settings.json")))
        {
            if (seen.Add(path))
                yield return path;
        }
        foreach (string path in ReadPlayerPathsFromJson(
            Path.Combine(local, "Fishstrap", "Settings.json")))
        {
            if (seen.Add(path))
                yield return path;
        }
        foreach (string path in ReadPlayerPathsFromJson(
            Path.Combine(local, "Voidstrap", "Settings.json")))
        {
            if (seen.Add(path))
                yield return path;
        }

        foreach (string path in ReadRegistryPlayerPaths())
        {
            if (seen.Add(path))
                yield return path;
        }
    }

    private static IEnumerable<string> FindPlayersUnder(string root)
    {
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            yield break;

        string[] found;
        try
        {
            found = Directory.GetFiles(
                root, "RobloxPlayerBeta.exe", SearchOption.AllDirectories);
        }
        catch
        {
            yield break;
        }

        foreach (string path in found)
        {
            if (path.IndexOf("WindowsApps", StringComparison.OrdinalIgnoreCase) >= 0)
                continue;
            yield return path;
        }
    }

    private static IEnumerable<string> ReadPlayerPathsFromJson(string jsonPath)
    {
        if (!File.Exists(jsonPath))
            yield break;

        string text;
        try
        {
            text = File.ReadAllText(jsonPath);
        }
        catch
        {
            yield break;
        }

        MatchCollection matches = Regex.Matches(
            text,
            @"[A-Za-z]:\\(?:[^""\\\r\n]+\\)*RobloxPlayerBeta\.exe",
            RegexOptions.IgnoreCase);
        foreach (Match m in matches)
        {
            string path = m.Value.Replace("\\\\", "\\");
            if (File.Exists(path))
                yield return path;
        }
    }

    private static IEnumerable<string> ReadRegistryPlayerPaths()
    {
        var paths = new List<string>();
        string[] keys = {
            @"Software\Roblox Corporation\Environments\roblox-player",
            @"Software\Roblox\RobloxStudio",
        };

        foreach (string subKey in keys)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(subKey))
                {
                    if (key == null)
                        continue;
                    foreach (string name in key.GetValueNames())
                    {
                        object val = key.GetValue(name);
                        string s = val as string;
                        if (s != null && s.IndexOf("RobloxPlayerBeta.exe",
                                StringComparison.OrdinalIgnoreCase) >= 0
                            && File.Exists(s))
                            paths.Add(s);
                    }
                }
            }
            catch
            {
            }
        }
        return paths;
    }

    // ----- Stop / close ---------------------------------------------------

    private void OnCloseOneClick(object sender, EventArgs e)
    {
        if (_clientList.SelectedItems.Count == 0)
        {
            AppendLog("Select a client in the list first.");
            return;
        }
        int pid;
        if (!int.TryParse(_clientList.SelectedItems[0].SubItems[2].Text, out pid))
            return;
        CloseClient(pid);
    }

    private void OnStopClick(object sender, EventArgs e)
    {
        int killed = StopAllPlayers();
        AppendLog("Stopped " + killed + " Roblox client(s).");
        RefreshStatus();
    }

    // Close one client by pid: polite WM_CLOSE first (saves settings),
    // then Kill as a fallback.
    private void CloseClient(int pid)
    {
        try
        {
            Process p = Process.GetProcessById(pid);
            if (p == null || p.HasExited)
                return;
            if (p.MainWindowHandle != IntPtr.Zero)
            {
                PostMessage(p.MainWindowHandle, WmClose, IntPtr.Zero, IntPtr.Zero);
                if (p.WaitForExit(5000))
                {
                    AppendLog("Closed client " + pid + ".");
                    RefreshStatus();
                    return;
                }
            }
            p.Kill();
            AppendLog("Force-stopped client " + pid + ".");
        }
        catch (Exception ex)
        {
            AppendLog("Could not close client " + pid + ": " + ex.Message);
        }
        RefreshStatus();
    }

    private static int StopAllPlayers()
    {
        bool graceful = Store.GetBool(Store.LoadSettings(), "gracefulClose", true);
        int killed = 0;
        List<Process> remaining = new List<Process>();
        foreach (Process process in
            Process.GetProcessesByName("RobloxPlayerBeta"))
        {
            try
            {
                if (process.HasExited)
                    continue;
                if (graceful && process.MainWindowHandle != IntPtr.Zero)
                {
                    PostMessage(process.MainWindowHandle, WmClose,
                        IntPtr.Zero, IntPtr.Zero);
                    remaining.Add(process);
                }
                else
                {
                    process.Kill();
                }
                killed++;
            }
            catch
            {
            }
        }

        if (remaining.Count > 0)
        {
            // Grace period: whoever exits politely is fine, the rest get killed.
            Thread.Sleep(3000);
            foreach (Process p in remaining)
            {
                try
                {
                    if (!p.HasExited)
                        p.Kill();
                }
                catch
                {
                }
            }
        }
        foreach (Process p in Process.GetProcessesByName("RobloxPlayerBeta"))
            try { p.Dispose(); } catch { }

        if (killed > 0)
            Thread.Sleep(800);
        return killed;
    }

    // ----- Status refresh ---------------------------------------------------

    private void OnTimerTick(object sender, EventArgs e)
    {
        if (_guardActive && EventNameHeldByRoblox())
        {
            _guardActive = false;
            AppendLog("Warning: Roblox took the singleton lock back. "
                + "Close all Roblox windows and press Launch again.");
        }
        RefreshStatus();
    }

    private static int CountPlayers()
    {
        int n = 0;
        foreach (Process p in Process.GetProcessesByName("RobloxPlayerBeta"))
        {
            try
            {
                if (!p.HasExited)
                    n++;
                p.Dispose();
            }
            catch
            {
                n++;
            }
        }
        return n;
    }

    // Rebuild the client list from live processes only. Exited processes are
    // dropped and their handles disposed, so rows always match reality.
    private sealed class ClientSnapshot
    {
        public int Pid;
        public string Nick = "Roblox client";
        public string Kind = "Roblox";
        public string Uptime = "-";
        public string Path = "-";
        public string WindowTitle = "-";
        public string Started = "-";
        public bool Expanded;
    }

    // Build everything the list needs up front, then touch the UI. A client
    // that dies mid-scan is simply skipped — no dead Process objects reach
    // the drawing code.
    private void RefreshStatus()
    {
        var clients = new List<ClientSnapshot>();
        foreach (Process p in Process.GetProcessesByName("RobloxPlayerBeta"))
        {
            int pid = 0;
            bool exited = true;
            try
            {
                exited = p.HasExited;
                if (!exited)
                    pid = p.Id;
            }
            catch
            {
                exited = true;
            }
            if (exited || pid == 0)
            {
                _expandedPids.Remove(pid);
                try { p.Dispose(); } catch { }
                continue;
            }

            var snap = new ClientSnapshot();
            snap.Pid = pid;
            snap.Expanded = _expandedPids.Contains(pid);

            string nick;
            lock (_nickLock)
            {
                if (!_nickByPid.TryGetValue(pid, out nick) || nick == null)
                {
                    nick = "Roblox client";
                    QueueNickLookup(pid, p.StartTime);
                }
            }
            snap.Nick = nick.Length > 32 ? nick.Substring(0, 32) + "…" : nick;

            string path = SafePath(p);
            snap.Path = ShortPath(path ?? "-");
            snap.Kind = path != null
                && path.IndexOf("WindowsApps", StringComparison.OrdinalIgnoreCase) >= 0
                ? "Store"
                : (path == null ? "Roblox" : "Classic");

            try
            {
                DateTime started = p.StartTime;
                TimeSpan up = DateTime.Now - started;
                snap.Uptime = up.Hours > 0
                    ? string.Format("{0}h {1}m", up.Hours, up.Minutes)
                    : string.Format("{0}m {1}s", up.Minutes, up.Seconds);
                snap.Started = started.ToString("dd MMM HH:mm:ss");
            }
            catch
            {
            }

            try
            {
                string title = p.MainWindowTitle;
                if (!string.IsNullOrEmpty(title))
                    snap.WindowTitle = title.Length > 60
                        ? title.Substring(0, 60) + "…" : title;
            }
            catch
            {
            }

            clients.Add(snap);
            try { p.Dispose(); } catch { }
        }
        clients.Sort(delegate (ClientSnapshot a, ClientSnapshot b)
        {
            return a.Pid.CompareTo(b.Pid);
        });

        _countLabel.Text = clients.Count == 1
            ? "1 client"
            : clients.Count + " clients";
        _countLabel.ForeColor = clients.Count > 0 ? AccentColor2 : MutedColor;
        _countLabel.BackColor = clients.Count > 0
            ? Color.FromArgb(36, 56, 152, 255)
            : PanelColor;

        _guardLabel.Text = _guardActive ? "Lock ON" : "Lock OFF";
        _guardLabel.ForeColor = _guardActive ? GoodColor : BadColor;
        _guardLabel.BackColor = _guardActive
            ? Color.FromArgb(36, 72, 210, 140)
            : Color.FromArgb(36, 240, 110, 120);

        // Remember previous selection so refresh doesn't steal it.
        int selectedPid = 0;
        if (_clientList.SelectedItems.Count > 0)
            int.TryParse(_clientList.SelectedItems[0].SubItems[2].Text,
                out selectedPid);

        _clientList.BeginUpdate();
        _clientList.Items.Clear();
        foreach (ClientSnapshot snap in clients)
        {
            ListViewItem item = new ListViewItem(snap.Expanded ? "▾" : "▸");
            item.SubItems.Add(snap.Nick);
            item.SubItems.Add(snap.Pid.ToString());
            item.SubItems.Add(snap.Kind);
            item.SubItems.Add(snap.Uptime);
            _clientList.Items.Add(item);

            if (snap.Expanded)
            {
                ListViewItem d1 = new ListViewItem("└  path");
                d1.SubItems.Add(snap.Path);
                d1.SubItems.Add("");
                d1.SubItems.Add("");
                d1.SubItems.Add("");
                _clientList.Items.Add(d1);

                ListViewItem d2 = new ListViewItem("└  window");
                d2.SubItems.Add(snap.WindowTitle);
                d2.SubItems.Add("");
                d2.SubItems.Add("");
                d2.SubItems.Add("");
                _clientList.Items.Add(d2);

                ListViewItem d3 = new ListViewItem("└  started");
                d3.SubItems.Add(snap.Started);
                d3.SubItems.Add("");
                d3.SubItems.Add("");
                d3.SubItems.Add("");
                _clientList.Items.Add(d3);
            }
        }

        // Restore selection.
        if (selectedPid != 0)
        {
            foreach (ListViewItem it in _clientList.Items)
            {
                int pid;
                if (int.TryParse(it.SubItems[2].Text, out pid) && pid == selectedPid)
                {
                    it.Selected = true;
                    break;
                }
            }
        }
        _clientList.EndUpdate();
    }

    // ----- Nick auto-detection -------------------------------------------

    // Touched from the UI thread (Add, in RefreshStatus) and from worker
    // threads (Remove, in finally) — every access must take _nickLock,
    // unsynchronized Add/Remove corrupts the HashSet's buckets.
    private readonly HashSet<int> _nickLookupBusy = new HashSet<int>();
    private readonly object _nickLock = new object();

    // Nicknames are known for clients we launched. For clients the user
    // opened themselves, resolve the Roblox username from the client's own
    // log file: it contains "userid:…" once the player authenticates, and
    // the public users API turns that into a username. Runs on a worker
    // thread so the UI never waits on disk or network.
    private void QueueNickLookup(int pid, DateTime started)
    {
        lock (_nickLock)
        {
            if (_nickLookupBusy.Contains(pid))
                return;
            _nickLookupBusy.Add(pid);
        }

        Thread worker = new Thread(delegate ()
        {
            try
            {
                string userId = FindUserIdInLogs(started);
                if (userId == null)
                    return; // not authenticated yet; retried on a later tick
                string name = RobloxApi.FetchUsernameById(userId);
                if (string.IsNullOrEmpty(name))
                    return;
                lock (_nickLock) { _nickByPid[pid] = name; }
                BeginInvoke((MethodInvoker)delegate { RefreshStatus(); });
            }
            catch
            {
            }
            finally
            {
                lock (_nickLock)
                {
                    _nickLookupBusy.Remove(pid);
                }
            }
        });
        worker.IsBackground = true;
        worker.Start();
    }

    // The player log whose file was CREATED at this client's start time.
    // Each client writes its own …Player_<id>.log; matching by creation
    // time (not "newest log with a userid") keeps two concurrent clients
    // from swapping nicknames.
    private static string FindUserIdInLogs(DateTime started)
    {
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData),
                "Roblox\\logs");
            if (!Directory.Exists(dir))
                return null;

            DateTime startUtc = started.ToUniversalTime();
            FileInfo best = null;
            TimeSpan bestGap = TimeSpan.MaxValue;
            foreach (FileInfo log in new DirectoryInfo(dir).GetFiles("*Player*.log"))
            {
                if (log.Name.IndexOf("Crash", StringComparison.OrdinalIgnoreCase) >= 0)
                    continue;
                DateTime created;
                try { created = log.CreationTimeUtc; }
                catch { continue; }
                // Log must begin at this client's launch (small slack both
                // ways for clock/queue delays).
                if (created < startUtc.AddSeconds(-3)
                    || created > startUtc.AddSeconds(20))
                    continue;
                TimeSpan gap = created - startUtc;
                if (gap < TimeSpan.Zero) gap = -gap;
                if (gap < bestGap)
                {
                    bestGap = gap;
                    best = log;
                }
            }
            if (best == null)
                return null;

            string text;
            try { text = File.ReadAllText(best.FullName); }
            catch { return null; }
            Match m = Regex.Match(text, @"userid:(\d+)");
            return m.Success ? m.Groups[1].Value : null;
        }
        catch
        {
            return null;
        }
    }

    private static string SafePath(Process process)
    {
        try
        {
            return process.MainModule.FileName;
        }
        catch
        {
            return null;
        }
    }

    private void AppendLog(string message)
    {
        if (_log.InvokeRequired)
        {
            _log.BeginInvoke((MethodInvoker)delegate { AppendLog(message); });
            return;
        }
        string line = DateTime.Now.ToString("HH:mm:ss") + "  " + message;
        if (_log.TextLength > 0)
            _log.AppendText(Environment.NewLine);
        _log.AppendText(line);
    }

    private void OnClosing(object sender, FormClosingEventArgs e)
    {
        _timer.Stop();
        ReleaseGuardHandles();
    }
}

// ----- Account model + storage ----------------------------------------

internal sealed class Account
{
    public string Nickname = "";   // shown in the UI (usually the Roblox username)
    public string Login = "";      // account login for auto-typing
    public string Password = "";
    public string Cookie = "";     // raw .ROBLOSECURITY value (optional)
    public string DatFile = "";    // captured RobloxCookies.dat snapshot (optional)
    public string PrivateLink = ""; // private server share link (optional)

    public override string ToString()
    {
        return DisplayName();
    }

    public string DisplayName()
    {
        if (!string.IsNullOrEmpty(Nickname))
            return Nickname;
        if (!string.IsNullOrEmpty(Login))
            return Login;
        return "Account";
    }
}

// Plain-text storage under %LOCALAPPDATA%\MultiRoblox.
// ponytail: accounts.txt is tab-separated plain text with passwords in it —
// fine for a local personal tool; switch to DPAPI-protected storage if this
// is ever shared between users.
internal static class Store
{
    public static string Dir
    {
        get
        {
            return Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData),
                "MultiRoblox");
        }
    }

    public static string AccountsDir
    {
        get { return Path.Combine(Dir, "accounts"); }
    }

    private static string AccountsFile
    {
        get { return Path.Combine(Dir, "accounts.txt"); }
    }

    private static string SettingsFile
    {
        get { return Path.Combine(Dir, "settings.txt"); }
    }

    public static List<Account> LoadAccounts()
    {
        var list = new List<Account>();
        try
        {
            if (!File.Exists(AccountsFile))
                return list;
            foreach (string raw in File.ReadAllLines(AccountsFile))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#"))
                    continue;
                string[] f = line.Split('\t');
                var a = new Account();
                if (f.Length > 0) a.Nickname = Unescape(f[0]);
                if (f.Length > 1) a.Login = Unescape(f[1]);
                if (f.Length > 2) a.Password = Unescape(f[2]);
                if (f.Length > 3) a.Cookie = Unescape(f[3]);
                if (f.Length > 4) a.DatFile = Unescape(f[4]);
                if (f.Length > 5) a.PrivateLink = Unescape(f[5]);
                list.Add(a);
            }
        }
        catch
        {
        }
        return list;
    }

    public static void SaveAccounts(List<Account> accounts)
    {
        Directory.CreateDirectory(Dir);
        var sb = new StringBuilder();
        sb.AppendLine("# nickname<TAB>login<TAB>password<TAB>cookie<TAB>datfile");
        foreach (Account a in accounts)
        {
            sb.AppendLine(Escape(a.Nickname) + "\t" + Escape(a.Login) + "\t"
                + Escape(a.Password) + "\t" + Escape(a.Cookie)
                + "\t" + Escape(a.DatFile) + "\t" + Escape(a.PrivateLink));
        }
        File.WriteAllText(AccountsFile, sb.ToString());
    }

    public static Dictionary<string, string> LoadSettings()
    {
        var map = new Dictionary<string, string>();
        try
        {
            if (!File.Exists(SettingsFile))
                return map;
            foreach (string raw in File.ReadAllLines(SettingsFile))
            {
                string line = raw.Trim();
                int eq = line.IndexOf('=');
                if (eq <= 0)
                    continue;
                map[line.Substring(0, eq)] = line.Substring(eq + 1);
            }
        }
        catch
        {
        }
        return map;
    }

    public static void SaveSettings(Dictionary<string, string> map)
    {
        Directory.CreateDirectory(Dir);
        var sb = new StringBuilder();
        foreach (KeyValuePair<string, string> kv in map)
            sb.AppendLine(kv.Key + "=" + kv.Value);
        File.WriteAllText(SettingsFile, sb.ToString());
    }

    public static bool GetBool(Dictionary<string, string> map, string key,
        bool fallback)
    {
        string v;
        if (!map.TryGetValue(key, out v))
            return fallback;
        return v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    public static int GetInt(Dictionary<string, string> map, string key,
        int fallback)
    {
        string v;
        if (!map.TryGetValue(key, out v))
            return fallback;
        int n;
        if (int.TryParse(v, out n))
            return n;
        return fallback;
    }

    private static string Escape(string s)
    {
        if (string.IsNullOrEmpty(s))
            return "";
        return s.Replace("\\", "\\\\").Replace("\t", "\\t")
            .Replace("\n", "\\n").Replace("\r", "");
    }

    private static string Unescape(string s)
    {
        if (string.IsNullOrEmpty(s))
            return "";
        var sb = new StringBuilder();
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '\\' && i + 1 < s.Length)
            {
                i++;
                char n = s[i];
                if (n == 't') sb.Append('\t');
                else if (n == 'n') sb.Append('\n');
                else sb.Append(n);
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }
}

// ----- Accounts dialog ---------------------------------------------------

internal sealed class AccountsForm : Form
{
    private readonly ListView _list = new ListView();
    private readonly Button _addButton = new Button();
    private readonly Button _editButton = new Button();
    private readonly Button _deleteButton = new Button();
    private readonly Button _bulkButton = new Button();
    private readonly Button _captureButton = new Button();
    private readonly Button _launchSelButton = new Button();
    private readonly Button _launchSelServerButton = new Button();
    private readonly Button _closeButton = new Button();

    // Set by ControllerForm; returns false when the launch was refused
    // (lock not held etc.).
    internal Func<List<Account>, string, bool> LaunchSelectedAccounts;

    public AccountsForm()
    {
        Text = "Accounts";
        FormBorderStyle = FormBorderStyle.Sizable;
        MinimizeBox = false;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(560, 420);
        BackColor = Color.FromArgb(14, 16, 22);
        ForeColor = Color.FromArgb(236, 239, 246);
        Font = new Font("Segoe UI", 9.25f);

        _list.View = View.Details;
        _list.FullRowSelect = true;
        _list.HeaderStyle = ColumnHeaderStyle.Nonclickable;
        _list.BorderStyle = BorderStyle.None;
        _list.BackColor = Color.FromArgb(26, 30, 40);
        _list.ForeColor = Color.FromArgb(236, 239, 246);
        _list.Font = new Font("Segoe UI", 9.5f);
        _list.Dock = DockStyle.Fill;
        _list.CheckBoxes = true;
        _list.Columns.Add("Nickname", 140);
        _list.Columns.Add("Login", 130);
        _list.Columns.Add("Password", 90);
        _list.Columns.Add("Cookie", 70);
        _list.Columns.Add("Dat", 50);
        _list.Resize += delegate
        {
            int w = _list.ClientSize.Width;
            _list.Columns[0].Width = (int)(w * 0.30);
            _list.Columns[1].Width = (int)(w * 0.26);
            _list.Columns[2].Width = (int)(w * 0.16);
            _list.Columns[3].Width = (int)(w * 0.16);
            _list.Columns[4].Width = (int)(w * 0.12);
        };

        Panel buttons = new Panel();
        buttons.Dock = DockStyle.Bottom;
        buttons.Height = 92; // two rows of buttons
        buttons.BackColor = Color.FromArgb(14, 16, 22);
        buttons.Padding = new Padding(12, 10, 12, 10);

        _launchSelButton.Text = "Launch selected";
        _launchSelServerButton.Text = "Launch selected → server…";
        _addButton.Text = "Add";
        _editButton.Text = "Edit";
        _deleteButton.Text = "Delete";
        _bulkButton.Text = "Paste many…";
        _captureButton.Text = "Capture current login";
        _closeButton.Text = "Close";
        _launchSelServerButton.ForeColor = AccentColorStatic;
        // Row 1: launch actions; row 2: account management. AutoSize sizes
        // each button to its full text; LayoutButtonRows positions them
        // once the real widths are known (on Load).
        Button[] row1 = { _launchSelButton, _launchSelServerButton };
        Button[] row2 = { _addButton, _editButton, _deleteButton, _bulkButton,
            _captureButton, _closeButton };
        var allButtons = new List<Button>(row1);
        allButtons.AddRange(row2);
        foreach (Button b in allButtons)
        {
            b.AutoSize = true;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderColor = Color.FromArgb(46, 52, 66);
            b.FlatAppearance.MouseOverBackColor = Color.FromArgb(34, 39, 52);
            b.BackColor = Color.FromArgb(26, 30, 40);
            b.ForeColor = Color.FromArgb(236, 239, 246);
            b.Font = new Font("Segoe UI Semibold", 9f);
            b.Cursor = Cursors.Hand;
            buttons.Controls.Add(b);
        }
        LayoutButtonRows();
        Load += delegate { LayoutButtonRows(); };
        Resize += delegate { LayoutButtonRows(); };
        _closeButton.Click += delegate { Close(); };
        _addButton.Click += OnAdd;
        _editButton.Click += OnEdit;
        _deleteButton.Click += OnDelete;
        _bulkButton.Click += OnBulk;
        _captureButton.Click += OnCapture;
        _launchSelButton.Click += OnLaunchSelected;
        _launchSelServerButton.Click += OnLaunchSelectedToServer;

        Controls.Add(_list);
        Controls.Add(buttons);

        Reload();
    }

    private static readonly Color AccentColorStatic = Color.FromArgb(110, 188, 255);

    // Lay the two button rows left-to-right using each button's AutoSize
    // width, right-aligning the row when it fits (12px margins).
    private void LayoutButtonRows()
    {
        Button[] row1 = { _launchSelButton, _launchSelServerButton };
        Button[] row2 = { _addButton, _editButton, _deleteButton, _bulkButton,
            _captureButton, _closeButton };
        int y1 = 10, y2 = 50;
        int x = 12;
        foreach (Button b in row1)
        {
            b.Location = new Point(x, y1);
            x += b.Width + 8;
        }
        x = 12;
        foreach (Button b in row2)
        {
            b.Location = new Point(x, y2);
            x += b.Width + 8;
        }
    }

    private List<Account> CheckedAccounts()
    {
        var picked = new List<Account>();
        foreach (ListViewItem it in _list.Items)
        {
            if (it.Checked)
                picked.Add(it.Tag as Account);
        }
        return picked;
    }

    private void OnLaunchSelected(object sender, EventArgs e)
    {
        List<Account> picked = CheckedAccounts();
        if (picked.Count == 0)
        {
            MessageBox.Show(this, "Tick the accounts to launch first.",
                "Accounts", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (LaunchSelectedAccounts == null || !LaunchSelectedAccounts(picked, null))
            return;
        Close();
    }

    private void OnLaunchSelectedToServer(object sender, EventArgs e)
    {
        List<Account> picked = CheckedAccounts();
        if (picked.Count == 0)
        {
            MessageBox.Show(this, "Tick the accounts to launch first.",
                "Accounts", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        string link = InputBox.Show(this, "Launch selected to private server",
            "Private server link for ALL selected clients "
            + "(share?code=… or games/…?privateServerLinkCode=…):", "");
        if (string.IsNullOrWhiteSpace(link))
            return;
        if (LaunchSelectedAccounts == null
            || !LaunchSelectedAccounts(picked, link.Trim()))
            return;
        Close();
    }

    private void Reload()
    {
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (Account a in Store.LoadAccounts())
        {
            ListViewItem it = new ListViewItem(a.DisplayName());
            it.SubItems.Add(a.Login);
            it.SubItems.Add(string.IsNullOrEmpty(a.Password) ? "-" : "••••••");
            it.SubItems.Add(string.IsNullOrEmpty(a.Cookie) ? "-" : "yes");
            it.SubItems.Add(string.IsNullOrEmpty(a.DatFile) ? "-" : "yes");
            it.Tag = a;
            _list.Items.Add(it);
        }
        _list.EndUpdate();
    }

    private Account Selected()
    {
        return _list.SelectedItems.Count > 0
            ? _list.SelectedItems[0].Tag as Account : null;
    }

    private void OnAdd(object sender, EventArgs e)
    {
        using (AccountEditForm f = new AccountEditForm(null))
        {
            if (f.ShowDialog(this) == DialogResult.OK)
                Reload();
        }
    }

    private void OnEdit(object sender, EventArgs e)
    {
        Account a = Selected();
        if (a == null)
            return;
        using (AccountEditForm f = new AccountEditForm(a))
        {
            if (f.ShowDialog(this) == DialogResult.OK)
                Reload();
        }
    }

    private void OnDelete(object sender, EventArgs e)
    {
        Account a = Selected();
        if (a == null)
            return;
        if (MessageBox.Show(this, "Delete account \"" + a.DisplayName()
            + "\"?", "Accounts", MessageBoxButtons.YesNo,
            MessageBoxIcon.Question) != DialogResult.Yes)
            return;
        List<Account> accounts = Store.LoadAccounts();
        accounts.RemoveAll(delegate (Account x)
        {
            return ReferenceEquals(x, a) || (x.Nickname == a.Nickname
                && x.Login == a.Login);
        });
        Store.SaveAccounts(accounts);
        Reload();
    }

    private void OnBulk(object sender, EventArgs e)
    {
        using (BulkAddForm f = new BulkAddForm())
        {
            if (f.ShowDialog(this) == DialogResult.OK)
                Reload();
        }
    }

    private void OnCapture(object sender, EventArgs e)
    {
        string cookie = Path.Combine(
            Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData),
            "Roblox\\LocalStorage\\RobloxCookies.dat");
        if (!File.Exists(cookie))
        {
            MessageBox.Show(this,
                "No RobloxCookies.dat found. Sign into Roblox once, then try again.",
                "Accounts", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        string nickname = InputBox.Show(this, "Capture current login",
            "Nickname for this account:", "");
        if (nickname == null)
            return;
        if (nickname.Trim().Length == 0)
            nickname = "Account";

        Directory.CreateDirectory(Store.AccountsDir);
        string safe = MakeFileName(nickname);
        string target = Path.Combine(Store.AccountsDir, safe + ".dat");
        try
        {
            File.Copy(cookie, target, true);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Could not copy the cookie file: " + ex.Message,
                "Accounts", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        List<Account> accounts = Store.LoadAccounts();
        accounts.Add(new Account
        {
            Nickname = nickname.Trim(),
            DatFile = target,
        });
        Store.SaveAccounts(accounts);
        Reload();
    }

    private static string MakeFileName(string name)
    {
        var sb = new StringBuilder();
        foreach (char c in name)
        {
            sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_'
                ? c : '_');
        }
        return sb.ToString();
    }
}

// ----- Account add/edit ---------------------------------------------------

internal sealed class AccountEditForm : Form
{
    private readonly TextBox _nick = new TextBox();
    private readonly TextBox _login = new TextBox();
    private readonly TextBox _password = new TextBox();
    private readonly TextBox _cookie = new TextBox();
    private readonly TextBox _privateLink = new TextBox();
    private readonly CheckBox _showPassword = new CheckBox();
    private readonly Account _original;

    public AccountEditForm(Account original)
    {
        _original = original;
        Text = original == null ? "Add account" : "Edit account";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = false;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(480, 316);
        BackColor = Color.FromArgb(14, 16, 22);
        ForeColor = Color.FromArgb(236, 239, 246);
        Font = new Font("Segoe UI", 9.25f);

        int y = 18;
        _nick.Text = original == null ? "" : original.Nickname;
        _login.Text = original == null ? "" : original.Login;
        _password.Text = original == null ? "" : original.Password;
        _cookie.Text = original == null ? "" : original.Cookie;
        _privateLink.Text = original == null ? "" : original.PrivateLink;
        _password.UseSystemPasswordChar = true;

        AddRow("Nickname (shown in the client list)", _nick, ref y);
        AddRow("Login", _login, ref y);
        AddRow("Password", _password, ref y, true);
        AddRow(".ROBLOSECURITY cookie (optional)", _cookie, ref y);
        AddRow("Private server link (optional)", _privateLink, ref y);

        _showPassword.Text = "  Show password";
        _showPassword.AutoSize = true;
        _showPassword.ForeColor = Color.FromArgb(138, 146, 164);
        _showPassword.Location = new Point(20, y + 2);
        _showPassword.CheckedChanged += delegate
        {
            _password.UseSystemPasswordChar = !_showPassword.Checked;
        };
        Controls.Add(_showPassword);

        Button ok = new Button();
        ok.Text = "Save";
        ok.Size = new Size(110, 32);
        ok.Location = new Point(ClientSize.Width - 232, ClientSize.Height - 44);
        ok.FlatStyle = FlatStyle.Flat;
        ok.FlatAppearance.BorderSize = 0;
        ok.BackColor = Color.FromArgb(56, 152, 255);
        ok.ForeColor = Color.White;
        ok.Font = new Font("Segoe UI Semibold", 9.5f);
        ok.Cursor = Cursors.Hand;
        ok.Click += OnSave;
        Controls.Add(ok);

        Button cancel = new Button();
        cancel.Text = "Cancel";
        cancel.Size = new Size(110, 32);
        cancel.Location = new Point(ClientSize.Width - 116, ClientSize.Height - 44);
        cancel.FlatStyle = FlatStyle.Flat;
        cancel.FlatAppearance.BorderColor = Color.FromArgb(46, 52, 66);
        cancel.BackColor = Color.FromArgb(26, 30, 40);
        cancel.ForeColor = Color.FromArgb(236, 239, 246);
        cancel.Cursor = Cursors.Hand;
        cancel.DialogResult = DialogResult.Cancel;
        Controls.Add(cancel);
        AcceptButton = ok;
        CancelButton = cancel;

        if (original != null && !string.IsNullOrEmpty(original.DatFile))
        {
            Label note = new Label();
            note.Text = "This account has a captured cookie file — it signs in automatically.";
            note.ForeColor = Color.FromArgb(72, 210, 140);
            note.AutoSize = true;
            note.Location = new Point(20, y + 28);
            Controls.Add(note);
            ClientSize = new Size(480, 280);
            ok.Top = ClientSize.Height - 44;
            cancel.Top = ok.Top;
        }
    }

    private void AddRow(string caption, TextBox box, ref int y, bool withShow = false)
    {
        Label l = new Label();
        l.Text = caption;
        l.AutoSize = true;
        l.ForeColor = Color.FromArgb(138, 146, 164);
        l.Location = new Point(20, y);
        Controls.Add(l);
        y += 20;
        box.Location = new Point(20, y);
        box.Size = new Size(ClientSize.Width - 40, 26);
        box.BackColor = Color.FromArgb(26, 30, 40);
        box.ForeColor = Color.FromArgb(236, 239, 246);
        box.BorderStyle = BorderStyle.FixedSingle;
        Controls.Add(box);
        y += 34;
    }

    private void OnSave(object sender, EventArgs e)
    {
        List<Account> accounts = Store.LoadAccounts();
        // _original belongs to the Accounts list view, not to the fresh copy
        // LoadAccounts() just made — find the matching stored account by
        // identity and edit that one, otherwise the edit is silently lost.
        Account target = null;
        if (_original != null)
        {
            foreach (Account a in accounts)
            {
                if (a.Nickname == _original.Nickname && a.Login == _original.Login
                    && a.Password == _original.Password && a.Cookie == _original.Cookie
                    && a.DatFile == _original.DatFile
                    && a.PrivateLink == _original.PrivateLink)
                {
                    target = a;
                    break;
                }
            }
            if (target == null)
            {
                // Account was removed/changed elsewhere; append as a new one.
                target = new Account();
                accounts.Add(target);
            }
        }
        else
        {
            target = new Account();
            accounts.Add(target);
        }
        target.Nickname = _nick.Text.Trim();
        target.Login = _login.Text.Trim();
        target.Password = _password.Text;
        target.Cookie = _cookie.Text.Trim();
        target.PrivateLink = _privateLink.Text.Trim();

        // Nickname left empty and a cookie pasted? Fetch the real username.
        if (target.Nickname.Length == 0 && !string.IsNullOrEmpty(target.Cookie))
            target.Nickname = RobloxApi.FetchUsername(target.Cookie) ?? target.Login;

        Store.SaveAccounts(accounts);
        DialogResult = DialogResult.OK;
        Close();
    }
}

// ----- Bulk paste -----------------------------------------------------------

// One account per line:  login:password  or  login:password:cookie
// A bare cookie line (starts with "|WARNING|" or is long base64-ish with
// _|WARNING:) is stored as a cookie-only account.
internal sealed class BulkAddForm : Form
{
    private readonly TextBox _input = new TextBox();

    public BulkAddForm()
    {
        Text = "Paste many accounts";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = false;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(560, 320);
        BackColor = Color.FromArgb(14, 16, 22);
        ForeColor = Color.FromArgb(236, 239, 246);
        Font = new Font("Segoe UI", 9.25f);

        Label hint = new Label();
        hint.Text = "One per line:\r\n  login:password\r\n  login:password:cookie\r\n"
            + "A bare .ROBLOSECURITY cookie on its own line also works.\r\n"
            + "Passwords may contain colons — the login is taken before the "
            + "first colon, the cookie after \"_|WARNING:\".";
        hint.ForeColor = Color.FromArgb(138, 146, 164);
        hint.AutoSize = true;
        hint.Location = new Point(16, 12);
        Controls.Add(hint);

        _input.Multiline = true;
        _input.ScrollBars = ScrollBars.Vertical;
        _input.BackColor = Color.FromArgb(26, 30, 40);
        _input.ForeColor = Color.FromArgb(236, 239, 246);
        _input.BorderStyle = BorderStyle.FixedSingle;
        _input.Font = new Font("Consolas", 9f);
        _input.Location = new Point(16, 88);
        _input.Size = new Size(ClientSize.Width - 32, ClientSize.Height - 140);
        _input.Anchor = AnchorStyles.Top | AnchorStyles.Bottom
            | AnchorStyles.Left | AnchorStyles.Right;
        Controls.Add(_input);

        Button ok = new Button();
        ok.Text = "Import";
        ok.Size = new Size(110, 32);
        ok.Location = new Point(ClientSize.Width - 236, ClientSize.Height - 44);
        ok.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
        ok.FlatStyle = FlatStyle.Flat;
        ok.FlatAppearance.BorderSize = 0;
        ok.BackColor = Color.FromArgb(56, 152, 255);
        ok.ForeColor = Color.White;
        ok.Font = new Font("Segoe UI Semibold", 9.5f);
        ok.Cursor = Cursors.Hand;
        ok.Click += OnImport;
        Controls.Add(ok);

        Button cancel = new Button();
        cancel.Text = "Cancel";
        cancel.Size = new Size(110, 32);
        cancel.Location = new Point(ClientSize.Width - 120, ClientSize.Height - 44);
        cancel.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
        cancel.FlatStyle = FlatStyle.Flat;
        cancel.FlatAppearance.BorderColor = Color.FromArgb(46, 52, 66);
        cancel.BackColor = Color.FromArgb(26, 30, 40);
        cancel.ForeColor = Color.FromArgb(236, 239, 246);
        cancel.Cursor = Cursors.Hand;
        cancel.DialogResult = DialogResult.Cancel;
        Controls.Add(cancel);
        CancelButton = cancel;
    }

    private static bool LooksLikeCookie(string s)
    {
        // Cookies start with the warning banner; checking the prefix (not
        // just "contains") keeps login:password:cookie lines out of here.
        return s.StartsWith("_|WARNING:", StringComparison.Ordinal)
            || s.StartsWith("WARNING:", StringComparison.OrdinalIgnoreCase);
    }

    private void OnImport(object sender, EventArgs e)
    {
        List<Account> added = new List<Account>();
        foreach (string rawLine in _input.Text.Split('\n'))
        {
            string line = rawLine.Trim().TrimEnd('\r');
            if (line.Length == 0 || line.StartsWith("#"))
                continue;

            var a = new Account();
            if (LooksLikeCookie(line))
            {
                a.Cookie = line;
            }
            else
            {
                // login:password[:cookie]. Passwords may contain colons and
                // cookies always contain "_|WARNING:" with colons of their
                // own, so split on the FIRST colon for the login, then find
                // the cookie by its WARNING marker; everything between is
                // the password.
                int firstColon = line.IndexOf(':');
                if (firstColon < 0)
                {
                    a.Login = line; // just a login
                }
                else
                {
                    a.Login = line.Substring(0, firstColon).Trim();
                    string rest = line.Substring(firstColon + 1);
                    int warn = rest.IndexOf("_|WARNING:", StringComparison.Ordinal);
                    if (warn >= 0)
                    {
                        a.Password = rest.Substring(0, warn).TrimEnd(':');
                        a.Cookie = rest.Substring(warn).Trim();
                    }
                    else
                    {
                        a.Password = rest.Trim();
                    }
                }
            }

            a.Nickname = a.Login;
            if (a.Nickname.Length == 0 && !string.IsNullOrEmpty(a.Cookie))
                a.Nickname = RobloxApi.FetchUsername(a.Cookie) ?? "Account";
            if (a.Nickname.Length == 0)
                a.Nickname = "Account";
            added.Add(a);
        }

        if (added.Count == 0)
            return;

        List<Account> accounts = Store.LoadAccounts();
        accounts.AddRange(added);
        Store.SaveAccounts(accounts);
        DialogResult = DialogResult.OK;
        Close();
    }
}

// ----- Settings dialog ---------------------------------------------------

internal sealed class SettingsForm : Form
{
    private readonly CheckBox _autoType = new CheckBox();
    private readonly CheckBox _graceful = new CheckBox();
    private readonly NumericUpDown _delay = new NumericUpDown();
    private readonly CheckBox _showLog = new CheckBox();

    public SettingsForm()
    {
        Text = "Settings";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = false;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(440, 236);
        BackColor = Color.FromArgb(14, 16, 22);
        ForeColor = Color.FromArgb(236, 239, 246);
        Font = new Font("Segoe UI", 9.25f);

        var settings = Store.LoadSettings();

        _autoType.Text = "  Auto-type login and password into new windows";
        _autoType.AutoSize = true;
        _autoType.Checked = Store.GetBool(settings, "autoType", true);
        _autoType.Location = new Point(20, 20);

        _graceful.Text = "  Close Roblox politely first (like the X button)";
        _graceful.AutoSize = true;
        _graceful.Checked = Store.GetBool(settings, "gracefulClose", true);
        _graceful.Location = new Point(20, 50);

        Label delayLabel = new Label();
        delayLabel.Text = "Delay between Launch All clients (seconds):";
        delayLabel.AutoSize = true;
        delayLabel.ForeColor = Color.FromArgb(138, 146, 164);
        delayLabel.Location = new Point(20, 84);

        _delay.Minimum = 1;
        _delay.Maximum = 60;
        _delay.Value = Store.GetInt(settings, "launchDelay", 4);
        _delay.Location = new Point(20, 106);
        _delay.Width = 64;
        _delay.BackColor = Color.FromArgb(26, 30, 40);
        _delay.ForeColor = Color.FromArgb(236, 239, 246);
        _delay.BorderStyle = BorderStyle.FixedSingle;

        _showLog.Text = "  Hide the activity log";
        _showLog.AutoSize = true;
        _showLog.Checked = Store.GetBool(settings, "hideLog", false);
        _showLog.Location = new Point(20, 144);

        Controls.Add(_autoType);
        Controls.Add(_graceful);
        Controls.Add(delayLabel);
        Controls.Add(_delay);
        Controls.Add(_showLog);

        Button ok = new Button();
        ok.Text = "Save";
        ok.Size = new Size(110, 32);
        ok.Location = new Point(ClientSize.Width - 236, ClientSize.Height - 44);
        ok.FlatStyle = FlatStyle.Flat;
        ok.FlatAppearance.BorderSize = 0;
        ok.BackColor = Color.FromArgb(56, 152, 255);
        ok.ForeColor = Color.White;
        ok.Font = new Font("Segoe UI Semibold", 9.5f);
        ok.Cursor = Cursors.Hand;
        ok.Click += OnSave;
        Controls.Add(ok);

        Button cancel = new Button();
        cancel.Text = "Cancel";
        cancel.Size = new Size(110, 32);
        cancel.Location = new Point(ClientSize.Width - 120, ClientSize.Height - 44);
        cancel.FlatStyle = FlatStyle.Flat;
        cancel.FlatAppearance.BorderColor = Color.FromArgb(46, 52, 66);
        cancel.BackColor = Color.FromArgb(26, 30, 40);
        cancel.ForeColor = Color.FromArgb(236, 239, 246);
        cancel.Cursor = Cursors.Hand;
        cancel.DialogResult = DialogResult.Cancel;
        Controls.Add(cancel);
        AcceptButton = ok;
        CancelButton = cancel;
    }

    private void OnSave(object sender, EventArgs e)
    {
        var settings = Store.LoadSettings();
        settings["autoType"] = _autoType.Checked ? "1" : "0";
        settings["gracefulClose"] = _graceful.Checked ? "1" : "0";
        settings["launchDelay"] = ((int)_delay.Value).ToString();
        settings["hideLog"] = _showLog.Checked ? "1" : "0";
        Store.SaveSettings(settings);
        DialogResult = DialogResult.OK;
        Close();
    }
}

// ----- Input box ------------------------------------------------------------

internal sealed class InputBox : Form
{
    private readonly TextBox _box = new TextBox();
    public string Value { get { return _box.Text; } }

    private InputBox(string title, string caption, string initial)
    {
        Text = title;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = false;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(380, 120);
        BackColor = Color.FromArgb(14, 16, 22);
        ForeColor = Color.FromArgb(236, 239, 246);
        Font = new Font("Segoe UI", 9.25f);

        Label l = new Label();
        l.Text = caption;
        l.AutoSize = true;
        l.ForeColor = Color.FromArgb(138, 146, 164);
        l.Location = new Point(16, 14);
        Controls.Add(l);

        _box.Text = initial;
        _box.Location = new Point(16, 38);
        _box.Size = new Size(348, 26);
        _box.BackColor = Color.FromArgb(26, 30, 40);
        _box.ForeColor = Color.FromArgb(236, 239, 246);
        _box.BorderStyle = BorderStyle.FixedSingle;
        Controls.Add(_box);

        Button ok = new Button();
        ok.Text = "OK";
        ok.Size = new Size(90, 30);
        ok.Location = new Point(188, 74);
        ok.FlatStyle = FlatStyle.Flat;
        ok.FlatAppearance.BorderSize = 0;
        ok.BackColor = Color.FromArgb(56, 152, 255);
        ok.ForeColor = Color.White;
        ok.DialogResult = DialogResult.OK;
        Controls.Add(ok);

        Button cancel = new Button();
        cancel.Text = "Cancel";
        cancel.Size = new Size(90, 30);
        cancel.Location = new Point(284, 74);
        cancel.FlatStyle = FlatStyle.Flat;
        cancel.FlatAppearance.BorderColor = Color.FromArgb(46, 52, 66);
        cancel.BackColor = Color.FromArgb(26, 30, 40);
        cancel.ForeColor = Color.FromArgb(236, 239, 246);
        cancel.DialogResult = DialogResult.Cancel;
        Controls.Add(cancel);
        AcceptButton = ok;
        CancelButton = cancel;
    }

    public static string Show(IWin32Window owner, string title,
        string caption, string initial)
    {
        using (InputBox box = new InputBox(title, caption, initial))
        {
            if (box.ShowDialog(owner) == DialogResult.OK)
                return box.Value;
            return null;
        }
    }
}

// ----- Roblox username lookup ----------------------------------------------

internal static class RobloxApi
{
    // Username for a numeric user id via the public users API (no auth).
    public static string FetchUsernameById(string userId)
    {
        try
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            using (WebClient web = new WebClient())
            {
                web.Headers.Add("User-Agent", "MultiRoblox");
                string json = web.DownloadString(
                    "https://users.roblox.com/v1/users/" + userId);
                Match m = Regex.Match(json, "\"name\"\\s*:\\s*\"([^\"]+)\"");
                return m.Success ? m.Groups[1].Value : null;
            }
        }
        catch
        {
            return null;
        }
    }

    // Resolves the Roblox username behind a .ROBLOSECURITY cookie.
    // Returns null when the cookie is invalid or the request fails.
    public static string FetchUsername(string cookie)
    {
        try
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            using (WebClient web = new WebClient())
            {
                web.Headers.Add("User-Agent", "MultiRoblox");
                web.Headers.Add("Cookie", ".ROBLOSECURITY=" + cookie);
                string json = web.UploadString(
                    "https://users.roblox.com/v1/users/authenticated", "");
                Match m = Regex.Match(json, "\"name\"\\s*:\\s*\"([^\"]+)\"");
                return m.Success ? m.Groups[1].Value : null;
            }
        }
        catch
        {
            return null;
        }
    }
}

internal static class Program
{
    private const string AppUserModelId = "AlmazIsDev.MultiRoblox";

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appID);

    [STAThread]
    private static void Main()
    {
        try { SetCurrentProcessExplicitAppUserModelID(AppUserModelId); }
        catch { }

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new ControllerForm());
    }
}
