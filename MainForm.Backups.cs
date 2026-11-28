namespace ReforgerLauncher;

// SAVE BACKUPS (Backups.cs) of every profile the servers and the game use: taken before the launcher starts one, when it
// stops (seen by the 3-second check of what runs), and while it runs every Advanced.BackupMinutes at a quiet moment.
// BACKUPS on the Console lists them per profile and puts chosen parts back.
public partial class MainForm
{
    readonly Dictionary<string, DateTime> lastRunBackup = new(StringComparer.OrdinalIgnoreCase);   // profile -> last good backup try
    readonly Dictionary<string, DateTime> nextBackupTry = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> activeProfiles = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> backingUp = new(StringComparer.OrdinalIgnoreCase);
    readonly object backupState = new();   // guards the three above (a backup ends on a worker thread)
    Button conBackups;

    string LauncherProfile => FullProfile(Path.Combine(App.Root, "profile"));
    string GameProfile => string.IsNullOrEmpty(App.DocsDir) ? "" : FullProfile(App.DocsDir);

    string FullProfile(string profile) =>
        string.IsNullOrEmpty(profile) ? "" : Path.GetFullPath(profile, App.Root).TrimEnd('\\');

    // The profiles the game uses right now (its -profile, else Documents\My Games\ArmaReforger).
    List<string> GameProfilesRunning()
    {
        var list = new List<string>();
        foreach (var name in Game.Running().Select(p => p.ProcessName).Distinct())
            foreach (var (_, cl) in Native.ProcessesNamed(name))
            {
                var p = Launch.ArgOf(cl, "profile");
                var root = p.Length > 0 ? FullProfile(p) : GameProfile;
                if (root.Length > 0 && !list.Contains(root, StringComparer.OrdinalIgnoreCase)) list.Add(root);
            }
        return list;
    }

    // Backs up a profile in the background (one at a time per profile). quiet: only at a moment its files have been
    // still for a while - else it's tried again in 15 s.
    void BackupSaves(string profile, string reason, bool quiet = false)
    {
        if (!App.Data.Advanced.Backups || string.IsNullOrEmpty(profile)) return;
        var root = FullProfile(profile);
        lock (backupState) if (!backingUp.Add(root)) return;
        var title = ProfileTitle(root);
        Task.Run(() =>
        {
            SaveBackups.Result r; string note = null;
            try
            {
                r = SaveBackups.Take(root, reason, quiet ? SaveBackups.QuietSeconds : 0);
                if (r == SaveBackups.Result.Taken) note = $"Backed up {title} ({SaveBackups.ReasonText(reason).ToLowerInvariant()}). BACKUPS lists them.";
            }
            catch (Exception ex) { r = SaveBackups.Result.Busy; note = $"The backup of {title} failed: {ex.Message}"; }
            // The bookkeeping here, not on the window's thread: a backup can end before the window exists (the first
            // server check runs while it's built).
            lock (backupState)
            {
                backingUp.Remove(root);
                if (r == SaveBackups.Result.Busy) nextBackupTry[root] = DateTime.Now.AddSeconds(15);
                else lastRunBackup[root] = DateTime.Now;
            }
            if (note != null && IsHandleCreated) try { BeginInvoke(() => AddNote(note)); } catch (InvalidOperationException) { }
        });
    }

    // From the 3-second check: a profile no longer used by any server or the game is backed up as it was left; one in use
    // is backed up every BackupMinutes at a quiet moment (and soon after it's first seen, when it has no backup yet).
    void WatchProfiles(List<ServerProc> procs)
    {
        if (!App.Data.Advanced.Backups) { activeProfiles.Clear(); return; }
        var now = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in procs) if (p.Profile.Length > 0) now.Add(FullProfile(p.Profile));
        foreach (var g in GameProfilesRunning()) now.Add(g);
        foreach (var gone in activeProfiles.Where(p => !now.Contains(p)).ToList())
        {
            activeProfiles.Remove(gone);
            BackupSaves(gone, "stop");
        }
        var every = TimeSpan.FromMinutes(Math.Max(1, App.Data.Advanced.BackupMinutes));
        foreach (var root in now)
        {
            activeProfiles.Add(root);
            bool due, wait;
            lock (backupState)
            {
                due = !lastRunBackup.TryGetValue(root, out var last) || DateTime.Now - last >= every;
                wait = nextBackupTry.TryGetValue(root, out var next) && DateTime.Now < next;
            }
            if (due && !wait) BackupSaves(root, "running", true);
        }
    }

    string ProfileTitle(string root)
    {
        if (root.Equals(LauncherProfile, StringComparison.OrdinalIgnoreCase)) return "the servers' profile";
        if (root.Equals(GameProfile, StringComparison.OrdinalIgnoreCase)) return "the game's profile";
        return $"profile {Path.GetFileName(root)}";
    }

    // Every profile there is something to back up or restore in: the servers' (profile\), the game's (Documents), PLAY
    // tests' (profile-test\), other profile* folders here, and any in use.
    List<(string Root, string Title)> KnownProfiles()
    {
        var list = new List<(string, string)>();
        void Add(string root, string title)
        {
            if (string.IsNullOrEmpty(root) || list.Any(x => x.Item1.Equals(root, StringComparison.OrdinalIgnoreCase))) return;
            if (!Directory.Exists(SaveBackups.DataDir(root)) && !Directory.Exists(SaveBackups.StoreDir(root))) return;
            list.Add((root, title));
        }
        Add(LauncherProfile, $"Servers  -  {LauncherProfile}");
        Add(GameProfile, $"The game  -  {GameProfile}");
        foreach (var d in Directory.GetDirectories(App.Root, "profile*").Order())
            Add(FullProfile(d), Path.GetFileName(d).Equals("profile-test", StringComparison.OrdinalIgnoreCase) ? $"PLAY tests  -  {d}" : Path.GetFileName(d));
        foreach (var r in activeProfiles) Add(r, r);
        return list;
    }

    bool ProfileInUse(string root, out string what)
    {
        var servers = Launch.Servers().Where(p => FullProfile(p.Profile).Equals(root, StringComparison.OrdinalIgnoreCase)).Select(p => Launch.Info(p).Name).ToList();
        if (GameProfilesRunning().Contains(root, StringComparer.OrdinalIgnoreCase)) servers.Add("the game");
        what = string.Join(", ", servers);
        return servers.Count > 0;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // The BACKUPS window

    void ShowBackupsDialog()
    {
        using var dlg = new Form
        {
            Text = "Backups", Size = new Size(1000, 640), StartPosition = FormStartPosition.CenterParent, Font = Font,
            MinimizeBox = false, ShowInTaskbar = false, BackColor = Theme.C("Back"), ForeColor = Theme.C("Text"),
        };
        Native.WindowChrome(dlg);
        var profiles = KnownProfiles();
        var combo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 520, Margin = new Padding(3, 4, 12, 3), MaxDropDownItems = 20 };
        foreach (var p in profiles) combo.Items.Add(p.Title);
        var info = Ui.NewLabel("", 0, "dim");
        var top = Ui.NewFlow(DockStyle.Top, Ui.NewLabel("Profile", 0, "dim"), combo, info);
        top.Padding = new Padding(10, 8, 10, 6);
        var list = new GridList { View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false, Dock = DockStyle.Fill };
        Theme.DoubleBuffer(list);
        list.Columns.Add("When", 210); list.Columns.Add("Why", 150); list.Columns.Add("What changed", 440); list.Columns.Add("Added", 80);
        list.Columns[3].TextAlign = HorizontalAlignment.Right;
        Theme.GridStyle(list);
        list.Resize += (s, e) => Theme.FillColumn(list, 2);
        list.MouseMove += (s, e) =>
        {
            var it = list.GetItemAt(5, e.Y);
            Tips.ShowAt(list, it?.Tag is SaveBackups.Snapshot sn ? Detail(sn) : null, e.Location);
        };
        list.MouseLeave += (s, e) => Tips.ShowAt(list, null, Point.Empty);
        var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(10, 0, 10, 0) };
        body.Controls.Add(list);

        string Root() => combo.SelectedIndex >= 0 ? profiles[combo.SelectedIndex].Root : null;
        SaveBackups.Snapshot Picked() => list.SelectedItems.Count > 0 ? list.SelectedItems[0].Tag as SaveBackups.Snapshot : null;

        static string Size_(long b) => b < 1024 ? $"{b} B" : b < 1 << 20 ? $"{b / 1024} KB" : b < 1L << 30 ? $"{b / 1048576.0:0.0} MB" : $"{b / 1073741824.0:0.00} GB";
        static string Changed(SaveBackups.Snapshot s)
        {
            var parts = s.Changed.Select(c =>
            {
                var d = SaveBackups.Describe(c);
                var t = d.Kind == "Game save" ? d.Title + " (game save)" : d.Title;
                return s.Played.TryGetValue(c, out var p) ? $"{t} ({SaveBackups.PlayText(p)} played)" : t;
            }).ToList();
            if (parts.Count == 0) return "nothing (a copy)";
            return parts.Count <= 4 ? string.Join(", ", parts) : string.Join(", ", parts.Take(4)) + $" and {parts.Count - 4} more";
        }
        static string Detail(SaveBackups.Snapshot s)
        {
            var lines = new List<string> { $"{s.Time:dddd d MMMM yyyy HH:mm:ss} - {SaveBackups.ReasonText(s.Reason)}", $"{s.FileCount} files, {Size_(s.DataBytes)} (this backup added {Size_(s.Added)})" };
            if (s.Changed.Count > 0) lines.Add("Changed: " + string.Join(", ", s.Changed.Take(12)) + (s.Changed.Count > 12 ? $" and {s.Changed.Count - 12} more" : ""));
            foreach (var p in s.Played) lines.Add($"{p.Key.Replace(".db\\", "")}: {SaveBackups.PlayText(p.Value)} played");
            if (s.Skipped.Count > 0) lines.Add("Not included: " + string.Join(", ", s.Skipped.Select(k => $"{k.P} ({Size_(k.S)}, {k.Why})")));
            return string.Join("\n", lines);
        }

        void Fill()
        {
            var root = Root();
            list.BeginUpdate();
            list.Items.Clear();
            if (root != null)
            {
                var snaps = SaveBackups.Snapshots(root);
                foreach (var s in snaps)
                {
                    var it = new ListViewItem(s.Time.ToString("ddd d MMM yyyy   HH:mm:ss")) { Tag = s };
                    it.SubItems.Add(SaveBackups.ReasonText(s.Reason));
                    it.SubItems.Add(Changed(s));
                    it.SubItems.Add(Size_(s.Added));
                    list.Items.Add(it);
                }
                info.Text = snaps.Count == 0 ? "No backups yet." : $"{snaps.Count} backups, {Size_(SaveBackups.StoreBytes(root))} on disk";
            }
            list.EndUpdate();
        }
        combo.SelectedIndexChanged += (s, e) => Ui.Safe(Fill);

        var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(8) };
        var close = Ui.NewButton("Close", null); close.DialogResult = DialogResult.Cancel;
        var restore = Ui.NewButton("Restore...", () =>
        {
            var s = Picked();
            if (s == null) { Ui.Message("Pick a backup in the list first."); return; }
            if (ProfileInUse(s.Root, out var what))
            {
                Ui.Message($"Stop {what} first: it would save over what's restored.", MessageBoxIcon.Warning);
                return;
            }
            if (ShowRestoreDialog(dlg, s)) Fill();
        }, "primary");
        var take = Ui.NewButton("Back up now", () =>
        {
            var root = Root();
            if (root == null) return;
            var r = SaveBackups.Take(root, "manual", ProfileInUse(root, out _) ? SaveBackups.QuietSeconds : 0);
            Fill();
            Status.Text = r switch
            {
                SaveBackups.Result.Taken => $"Backed up {ProfileTitle(root)}.",
                SaveBackups.Result.Unchanged => "Nothing changed since the last backup.",
                SaveBackups.Result.Empty => "That profile holds nothing to back up.",
                _ => "It's saving right now - try again in a moment.",
            };
        });
        var export = Ui.NewButton("Save as zip...", () =>
        {
            var s = Picked();
            if (s == null) { Ui.Message("Pick a backup in the list first."); return; }
            using var sfd = new SaveFileDialog { Filter = "Zip files (*.zip)|*.zip", FileName = $"{Path.GetFileName(s.Root)} {s.Time:yyyy-MM-dd HH-mm}.zip" };
            if (sfd.ShowDialog(dlg) != DialogResult.OK) return;
            SaveBackups.ExportZip(s, sfd.FileName);
            Status.Text = $"Saved {sfd.FileName}.";
        });
        var open = Ui.NewButton("Open folder", () =>
        {
            var root = Root();
            if (root == null) return;
            Directory.CreateDirectory(SaveBackups.StoreDir(root));
            Launch.Open(SaveBackups.StoreDir(root));
        });
        bar.Controls.AddRange(new Control[] { close, restore, take, export, open });
        Tips.Set(restore, "Puts parts of the picked backup back - you choose which (the game or server must be stopped). The profile is backed up first, so it can be undone.");
        Tips.Set(take, "Backs up the profile now if it changed since its last backup.");
        Tips.Set(export, "Writes everything in the picked backup into one zip, as it was.");
        Tips.Set(open, "Where this profile's backups are stored (objects = each file's content once, snapshots = what each backup holds).");
        Tips.Set(info, $"Kept: the newest {SaveBackups.KeepRecent}, plus the newest of each of the last {SaveBackups.KeepDays} days; \"before a restore\" ones always. " +
            "A file stored once serves every backup that has it, so a backup takes only what changed.");
        list.DoubleClick += (s, e) => restore.PerformClick();

        dlg.Controls.Add(body);
        dlg.Controls.Add(top);
        dlg.Controls.Add(bar);
        dlg.CancelButton = close;
        Theme.Style(dlg);
        if (profiles.Count > 0) combo.SelectedIndex = 0; else info.Text = "No profiles found.";
        dlg.ShowDialog(this);
    }

    // Which parts of a backup to put back: its campaigns, game saves, settings and mod folders, each marked same / differs /
    // not there now. Saves that differ are ticked. True when something was restored.
    bool ShowRestoreDialog(Form owner, SaveBackups.Snapshot s)
    {
        var items = SaveBackups.Items(s);
        using var dlg = new Form
        {
            Text = $"Restore from {s.Time:ddd d MMM HH:mm:ss}", Size = new Size(860, 560), StartPosition = FormStartPosition.CenterParent, Font = Font,
            MinimizeBox = false, ShowInTaskbar = false, BackColor = Theme.C("Back"), ForeColor = Theme.C("Text"),
        };
        Native.WindowChrome(dlg);
        var head = Ui.NewLabel("Tick what to put back. Each ticked part is replaced as a whole by the backup's copy; the rest stays as it is now.", 820, "dim");
        var top = Ui.NewFlow(DockStyle.Top, head); top.Padding = new Padding(10, 8, 10, 6);
        var list = new GridList { View = View.Details, FullRowSelect = true, HideSelection = false, Dock = DockStyle.Fill, CheckColumn = true };
        list.UseRows();
        Theme.DoubleBuffer(list);
        list.Columns.Add("Part", 330); list.Columns.Add("Kind", 130); list.Columns.Add("In the backup", 150); list.Columns.Add("Now", 150);
        Theme.GridStyle(list);
        list.Resize += (s2, e) => Theme.FillColumn(list, 0);
        list.Rows = items.Select(x =>
        {
            var now = x.State == "same" ? "the same" : x.State;
            if (x.Item.Kind == "Campaign save" && SaveBackups.PlayedNow(s.Root, x.Item.Root) is { } pn && x.State == "differs") now = $"differs ({SaveBackups.PlayText(pn)} played)";
            var it = new ListViewItem(x.Item.Title) { Tag = x.Item.Root, Checked = x.Item.IsSave && x.State != "same" };
            it.SubItems.Add(x.Item.Kind);
            it.SubItems.Add(x.Played is { } p ? $"{SaveBackups.PlayText(p)} played" : "");
            it.SubItems.Add(now);
            if (x.State == "same") it.ForeColor = Theme.C("Dim");
            return it;
        }).ToArray();
        list.CheckToggled += i => { var it = list.Rows[i]; it.Checked = !it.Checked; list.InvalidateRow(i); };
        var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(10, 0, 10, 0) };
        body.Controls.Add(list);
        var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(8) };
        var cancel = Ui.NewButton("Cancel", null); cancel.DialogResult = DialogResult.Cancel;
        var go = Ui.NewButton("Restore", null, "primary"); go.DialogResult = DialogResult.OK;
        var all = Ui.NewButton("Tick all", () => { foreach (var it in list.Rows) it.Checked = true; list.Invalidate(); });
        var none = Ui.NewButton("Tick none", () => { foreach (var it in list.Rows) it.Checked = false; list.Invalidate(); });
        bar.Controls.AddRange(new Control[] { cancel, go, all, none });
        Tips.Set(go, "Backs up the profile as it is now (\"before a restore\", never removed), then puts the ticked parts back.");
        dlg.Controls.Add(body); dlg.Controls.Add(top); dlg.Controls.Add(bar);
        dlg.CancelButton = cancel;
        Theme.Style(dlg);
        if (dlg.ShowDialog(owner) != DialogResult.OK) return false;
        var chosen = list.Rows.Where(it => it.Checked).Select(it => (string)it.Tag).ToList();
        if (chosen.Count == 0) { Ui.Message("Nothing was ticked, so nothing was restored."); return false; }
        if (ProfileInUse(s.Root, out var what)) { Ui.Message($"Stop {what} first: it would save over what's restored.", MessageBoxIcon.Warning); return false; }
        SaveBackups.Restore(s, chosen);
        Status.Text = $"Restored {chosen.Count} part(s) from {s.Time:ddd d MMM HH:mm}.";
        Ui.Message($"Put back from {s.Time:ddd d MMM HH:mm:ss}:\n\n" + string.Join("\n", chosen.Select(c => "- " + SaveBackups.Describe(c).Title)) +
            "\n\nWhat was there before is in the backup \"Before a restore\". Start the server or game to continue from the restored save.");
        return true;
    }

    // Test hook: what the Backups window would offer for a backup, ticked or not.
    public List<(string Root, bool Checked)> RestoreChoices(SaveBackups.Snapshot s) =>
        SaveBackups.Items(s).Select(x => (x.Item.Root, x.Item.IsSave && x.State != "same")).ToList();
}
