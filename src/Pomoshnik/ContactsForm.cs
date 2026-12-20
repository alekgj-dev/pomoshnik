using System.Drawing;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace Pomoshnik;

/// <summary>
/// Simple, keyboard- and NVDA-accessible WinForms editor for contacts.json and profile.json,
/// so a non-technical helper never has to hand-edit JSON (with a Notepad fallback button).
/// </summary>
sealed class ContactsForm : Form
{
    static readonly JsonDocumentOptions Tolerant = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    static readonly JsonSerializerOptions JsonOut = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    static ContactsForm? _openInstance;
    static bool _visualStylesReady;

    readonly TabControl _tabs;
    readonly Label _statusLabel;
    readonly Button _closeButton;

    // Tab 0: Contacts
    readonly ListBox _contactsList;
    readonly TextBox _txtName;
    readonly TextBox _txtNicknames;
    readonly TextBox _txtEmails;
    readonly TextBox _txtPhones;
    readonly TextBox _txtNote;
    readonly Button _btnNewContact;
    readonly Button _btnSaveContact;
    readonly Button _btnDeleteContact;
    readonly Button _btnOpenContactsJson;
    List<UserFiles.Contact> _contacts = new();
    int _editingIndex = -1;

    // Tab 1: Profile
    readonly TextBox _profName;
    readonly TextBox _profCity;
    readonly TextBox _profHelperName;
    readonly TextBox _profHelperPhone;
    readonly TextBox _profYouTube;
    readonly TextBox _profRadioTv;
    readonly TextBox _profNotes;
    readonly Button _btnSaveProfile;
    readonly Button _btnOpenProfileJson;

    ContactsForm(int initialTab)
    {
        Text = "Помошник – Контакти и податоци";
        Font = new Font("Segoe UI", 10F);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(700, 540);
        ClientSize = new Size(780, 580);
        ShowInTaskbar = true;
        if (TrayApp.LoadAppIcon() is { } appIcon)
        {
            Icon = appIcon;
            FormClosed += (_, _) => appIcon.Dispose();
        }

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            Padding = new Padding(10),
        };
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _tabs = new TabControl
        {
            Dock = DockStyle.Fill,
            AccessibleName = "Избор помеѓу контакти и податоци за корисникот",
            TabIndex = 0,
        };

        // ------------------------------------------------------------------ Tab 0: Контакти
        var contactsPage = new TabPage("Контакти") { Padding = new Padding(10) };
        var contactsLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
        };
        contactsLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 36F));
        contactsLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 64F));
        contactsLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

        var leftPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            Padding = new Padding(0, 0, 10, 0),
        };
        leftPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        leftPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

        var listLabel = new Label
        {
            Text = "Зачувани контакти:",
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 6),
            TabIndex = 0,
        };
        _contactsList = new ListBox
        {
            Dock = DockStyle.Fill,
            IntegralHeight = false,
            AccessibleName = "Список на контакти",
            TabIndex = 1,
        };
        _contactsList.SelectedIndexChanged += (_, _) => OnContactSelected();
        leftPanel.Controls.Add(listLabel, 0, 0);
        leftPanel.Controls.Add(_contactsList, 0, 1);

        var rightPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 11,
        };
        for (int i = 0; i < 10; i++) rightPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        rightPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

        int tabIdx = 2;
        _txtName = AddField(rightPanel, 0, "Име:", "Име на контактот", ref tabIdx);
        _txtNicknames = AddField(rightPanel, 2, "Прекари (одделени со запирка):", "Прекари, одделени со запирка", ref tabIdx);
        _txtEmails = AddField(rightPanel, 4, "Е-пошта (одделени со запирка):", "Е-пошта, одделени со запирка", ref tabIdx);
        _txtPhones = AddField(rightPanel, 6, "Телефон (одделени со запирка):", "Телефонски броеви, одделени со запирка", ref tabIdx);
        _txtNote = AddField(rightPanel, 8, "Забелешка:", "Забелешка за контактот", ref tabIdx);

        var contactButtons = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            AutoSize = true,
            Margin = new Padding(0, 12, 0, 0),
        };
        _btnNewContact = MakeButton("Нов контакт", ref tabIdx, (_, _) => StartNewContact());
        _btnSaveContact = MakeButton("Зачувај контакт", ref tabIdx, (_, _) => SaveCurrentContact());
        _btnDeleteContact = MakeButton("Избриши", ref tabIdx, (_, _) => DeleteCurrentContact());
        _btnOpenContactsJson = MakeButton("Отвори JSON во Notepad", ref tabIdx, (_, _) => OpenContactsNotepad());
        contactButtons.Controls.AddRange(new Control[] { _btnNewContact, _btnSaveContact, _btnDeleteContact, _btnOpenContactsJson });
        rightPanel.Controls.Add(contactButtons, 0, 10);

        contactsLayout.Controls.Add(leftPanel, 0, 0);
        contactsLayout.Controls.Add(rightPanel, 1, 0);
        contactsPage.Controls.Add(contactsLayout);

        // ------------------------------------------------------------------ Tab 1: Податоци за него
        var profilePage = new TabPage("Податоци за него") { Padding = new Padding(10) };
        var profileLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 8,
            AutoScroll = true,
        };
        profileLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        profileLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        for (int i = 0; i < 6; i++) profileLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        profileLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        profileLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        int pTab = 0;
        _profName = AddRow(profileLayout, 0, "Име:", "Име на корисникот", ref pTab);
        _profCity = AddRow(profileLayout, 1, "Град (за времето):", "Град за временската прогноза", ref pTab);
        _profHelperName = AddRow(profileLayout, 2, "Име на помошникот:", "Име на помошникот", ref pTab);
        _profHelperPhone = AddRow(profileLayout, 3, "Телефон на помошникот:", "Телефон на помошникот", ref pTab);
        _profYouTube = AddRow(profileLayout, 4, "Омилени YouTube канали:", "Омилени YouTube канали, одделени со запирка", ref pTab);
        _profRadioTv = AddRow(profileLayout, 5, "Омилено радио/ТВ:", "Омилено радио или телевизија, одделени со запирка", ref pTab);

        var notesLabel = new Label
        {
            Text = "Белешки:",
            AutoSize = true,
            Anchor = AnchorStyles.Left | AnchorStyles.Top,
            Margin = new Padding(0, 8, 12, 4),
            TabIndex = pTab++,
        };
        _profNotes = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            AcceptsReturn = true,
            ScrollBars = ScrollBars.Vertical,
            MinimumSize = new Size(200, 80),
            Margin = new Padding(0, 4, 0, 6),
            AccessibleName = "Белешки за корисникот",
            TabIndex = pTab++,
        };
        profileLayout.Controls.Add(notesLabel, 0, 6);
        profileLayout.Controls.Add(_profNotes, 1, 6);

        var profileButtons = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            AutoSize = true,
            Margin = new Padding(0, 10, 0, 0),
        };
        _btnSaveProfile = MakeButton("Зачувај податоци", ref pTab, (_, _) => SaveProfile());
        _btnOpenProfileJson = MakeButton("Отвори JSON во Notepad", ref pTab, (_, _) => OpenProfileNotepad());
        profileButtons.Controls.AddRange(new Control[] { _btnSaveProfile, _btnOpenProfileJson });
        profileLayout.Controls.Add(profileButtons, 1, 7);
        profilePage.Controls.Add(profileLayout);

        _tabs.TabPages.Add(contactsPage);
        _tabs.TabPages.Add(profilePage);
        _tabs.SelectedIndexChanged += (_, _) => UpdateAcceptButton();

        // ------------------------------------------------------------------ Bottom bar
        var bottomBar = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            AutoSize = true,
            Margin = new Padding(0, 8, 0, 0),
        };
        bottomBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        bottomBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        _statusLabel = new Label
        {
            Text = "",
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            ForeColor = SystemColors.ControlText,
            AccessibleName = "Статус",
            Margin = new Padding(2, 6, 10, 0),
        };
        _closeButton = new Button
        {
            Text = "Затвори",
            AutoSize = true,
            Padding = new Padding(12, 4, 12, 4),
            DialogResult = DialogResult.Cancel,
            TabIndex = 100,
        };
        _closeButton.Click += (_, _) => Close();

        bottomBar.Controls.Add(_statusLabel, 0, 0);
        bottomBar.Controls.Add(_closeButton, 1, 0);

        root.Controls.Add(_tabs, 0, 0);
        root.Controls.Add(bottomBar, 0, 1);
        Controls.Add(root);

        CancelButton = _closeButton;

        LoadContactsData();
        LoadProfileData();
        SelectTab(initialTab);
    }

    /// <summary>Opens the window modally (for --edit-contacts / --edit-profile CLI flags). Always returns 0.</summary>
    public static int ShowDialogStandalone(int initialTab = 0)
    {
        EnsureVisualStyles();
        using var form = new ContactsForm(initialTab);
        form.ShowDialog();
        return 0;
    }

    /// <summary>Opens the window modelessly from the tray menu, reusing an existing window if already open.</summary>
    public static void ShowModeless(int initialTab = 0)
    {
        if (_openInstance is { IsDisposed: false } existing)
        {
            existing.SelectTab(initialTab);
            if (existing.WindowState == FormWindowState.Minimized) existing.WindowState = FormWindowState.Normal;
            existing.BringToFront();
            existing.Activate();
            return;
        }
        var form = new ContactsForm(initialTab);
        _openInstance = form;
        form.FormClosed += (_, _) => { if (ReferenceEquals(_openInstance, form)) _openInstance = null; };
        form.Show();
        form.BringToFront();
        form.Activate();
    }

    static void EnsureVisualStyles()
    {
        if (_visualStylesReady) return;
        _visualStylesReady = true;
        try
        {
            Application.SetHighDpiMode(HighDpiMode.SystemAware);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
        }
        catch (InvalidOperationException)
        {
            // Already initialized (e.g. inside the tray app).
        }
    }

    void SelectTab(int index)
    {
        _tabs.SelectedIndex = Math.Clamp(index, 0, _tabs.TabPages.Count - 1);
        UpdateAcceptButton();
    }

    void UpdateAcceptButton() => AcceptButton = _tabs.SelectedIndex == 0 ? _btnSaveContact : _btnSaveProfile;

    // ------------------------------------------------------------------ UI builders

    static TextBox AddField(TableLayoutPanel panel, int labelRow, string labelText, string accessibleName, ref int tabIndex)
    {
        var label = new Label
        {
            Text = labelText,
            AutoSize = true,
            Margin = new Padding(0, labelRow == 0 ? 0 : 8, 0, 2),
            TabIndex = tabIndex++,
        };
        var box = new TextBox
        {
            Dock = DockStyle.Top,
            AccessibleName = accessibleName,
            Margin = new Padding(0, 0, 0, 2),
            TabIndex = tabIndex++,
        };
        panel.Controls.Add(label, 0, labelRow);
        panel.Controls.Add(box, 0, labelRow + 1);
        return box;
    }

    static TextBox AddRow(TableLayoutPanel panel, int row, string labelText, string accessibleName, ref int tabIndex)
    {
        var label = new Label
        {
            Text = labelText,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 6, 12, 6),
            TabIndex = tabIndex++,
        };
        var box = new TextBox
        {
            Dock = DockStyle.Fill,
            AccessibleName = accessibleName,
            Margin = new Padding(0, 4, 0, 4),
            TabIndex = tabIndex++,
        };
        panel.Controls.Add(label, 0, row);
        panel.Controls.Add(box, 1, row);
        return box;
    }

    static Button MakeButton(string text, ref int tabIndex, EventHandler onClick)
    {
        var button = new Button
        {
            Text = text,
            AutoSize = true,
            Padding = new Padding(10, 4, 10, 4),
            Margin = new Padding(0, 4, 8, 4),
            TabIndex = tabIndex++,
        };
        button.Click += onClick;
        return button;
    }

    // ------------------------------------------------------------------ Contacts logic

    void LoadContactsData(string? selectName = null)
    {
        try
        {
            _contacts = UserFiles.LoadContacts() ?? new List<UserFiles.Contact>();
        }
        catch (JsonException ex)
        {
            Logger.Error("contacts.json could not be loaded in ContactsForm", ex);
            _contacts = new List<UserFiles.Contact>();
            SetStatus($"Грешка во contacts.json (ред {ex.LineNumber + 1}). Можете да ја поправите во Notepad.");
        }

        _contactsList.BeginUpdate();
        _contactsList.Items.Clear();
        foreach (var c in _contacts) _contactsList.Items.Add(c.Name);
        _contactsList.EndUpdate();

        int indexToSelect = selectName != null
            ? _contacts.FindIndex(c => c.Name.Equals(selectName, StringComparison.OrdinalIgnoreCase))
            : (_contacts.Count > 0 ? 0 : -1);

        if (indexToSelect >= 0 && indexToSelect < _contactsList.Items.Count)
            _contactsList.SelectedIndex = indexToSelect;
        else
            StartNewContact(focusName: false);
    }

    void OnContactSelected()
    {
        int idx = _contactsList.SelectedIndex;
        if (idx < 0 || idx >= _contacts.Count)
        {
            _editingIndex = -1;
            _btnDeleteContact.Enabled = false;
            return;
        }
        _editingIndex = idx;
        var c = _contacts[idx];
        _txtName.Text = c.Name;
        _txtNicknames.Text = string.Join(", ", c.Nicknames);
        _txtEmails.Text = string.Join(", ", c.Emails);
        _txtPhones.Text = string.Join(", ", c.Phones);
        _txtNote.Text = c.Note;
        _btnDeleteContact.Enabled = true;
    }

    void StartNewContact(bool focusName = true)
    {
        _contactsList.ClearSelected();
        _editingIndex = -1;
        _txtName.Text = "";
        _txtNicknames.Text = "";
        _txtEmails.Text = "";
        _txtPhones.Text = "";
        _txtNote.Text = "";
        _btnDeleteContact.Enabled = false;
        if (focusName) _txtName.Focus();
    }

    void SaveCurrentContact()
    {
        var name = _txtName.Text.Trim();
        if (name.Length == 0)
        {
            MessageBox.Show(this, "Внесете име за контактот.", "Помошник", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            _txtName.Focus();
            return;
        }

        var contact = new UserFiles.Contact(
            name,
            SplitCsv(_txtNicknames.Text),
            SplitCsv(_txtEmails.Text),
            SplitCsv(_txtPhones.Text),
            _txtNote.Text.Trim());

        if (_editingIndex >= 0 && _editingIndex < _contacts.Count)
        {
            _contacts[_editingIndex] = contact;
        }
        else
        {
            int existing = _contacts.FindIndex(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (existing >= 0) _contacts[existing] = contact;
            else _contacts.Add(contact);
        }

        try
        {
            UserFiles.SaveContacts(_contacts);
            LoadContactsData(selectName: name);
            SetStatus($"Контактот „{name}“ е зачуван.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Error("ContactsForm: failed to save contacts.json", ex);
            MessageBox.Show(this, "Не можев да ги зачувам контактите: " + ex.Message, "Помошник", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    void DeleteCurrentContact()
    {
        int idx = _contactsList.SelectedIndex;
        if (idx < 0 || idx >= _contacts.Count) return;
        var name = _contacts[idx].Name;
        var answer = MessageBox.Show(this, $"Да се избрише контактот „{name}“?", "Потврда за бришење",
            MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes) return;

        _contacts.RemoveAt(idx);
        try
        {
            UserFiles.SaveContacts(_contacts);
            LoadContactsData();
            SetStatus($"Контактот „{name}“ е избришан.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Error("ContactsForm: failed to save contacts.json after delete", ex);
            MessageBox.Show(this, "Не можев да го избришам контактот: " + ex.Message, "Помошник", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    void OpenContactsNotepad()
    {
        UserFiles.Edit(AppPaths.ContactsFile, UserFiles.ContactsTemplate);
        SetStatus("Отворено во Notepad. По зачувување, повторно отворете го овој прозорец за освежување.");
    }

    // ------------------------------------------------------------------ Profile logic

    void LoadProfileData()
    {
        if (!File.Exists(AppPaths.ProfileFile)) return;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(AppPaths.ProfileFile), Tolerant);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            _profName.Text = ReadString(root, "name");
            _profCity.Text = ReadString(root, "city");
            _profHelperName.Text = ReadString(root, "helperName");
            _profHelperPhone.Text = ReadString(root, "helperPhone");
            _profYouTube.Text = string.Join(", ", ReadArray(root, "favouriteYouTubeChannels"));
            _profRadioTv.Text = string.Join(", ", ReadArray(root, "favouriteRadioOrTv"));
            _profNotes.Text = ReadString(root, "notes");
        }
        catch (JsonException ex)
        {
            Logger.Error("profile.json could not be loaded in ContactsForm", ex);
            SetStatus($"Грешка во profile.json (ред {ex.LineNumber + 1}). Можете да ја поправите во Notepad.");
        }
        catch (IOException ex)
        {
            Logger.Error("profile.json could not be read in ContactsForm", ex);
        }
    }

    void SaveProfile()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(AppPaths.ProfileFile)!);
            var text = File.Exists(AppPaths.ProfileFile) ? File.ReadAllText(AppPaths.ProfileFile) : UserFiles.ProfileTemplate;

            text = ProfileSetter.SetField(text, "name", _profName.Text.Trim());
            text = ProfileSetter.SetField(text, "city", _profCity.Text.Trim());
            text = ProfileSetter.SetField(text, "helperName", _profHelperName.Text.Trim());
            text = ProfileSetter.SetField(text, "helperPhone", _profHelperPhone.Text.Trim());
            text = SetArrayField(text, "favouriteYouTubeChannels", SplitCsv(_profYouTube.Text));
            text = SetArrayField(text, "favouriteRadioOrTv", SplitCsv(_profRadioTv.Text));
            text = ProfileSetter.SetField(text, "notes", _profNotes.Text.Trim());

            var tmp = AppPaths.ProfileFile + ".tmp";
            File.WriteAllText(tmp, text, new UTF8Encoding(false));
            File.Move(tmp, AppPaths.ProfileFile, overwrite: true);
            Logger.Info("profile.json saved from ContactsForm");
            SetStatus("Податоците се зачувани.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Error("ContactsForm: failed to save profile.json", ex);
            MessageBox.Show(this, "Не можев да ги зачувам податоците: " + ex.Message, "Помошник", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    void OpenProfileNotepad()
    {
        UserFiles.Edit(AppPaths.ProfileFile, UserFiles.ProfileTemplate);
        SetStatus("Отворено во Notepad.");
    }

    /// <summary>Replaces "key": [ ... ] in place while preserving // comments, or inserts after the first {.</summary>
    static string SetArrayField(string text, string key, IReadOnlyList<string> values)
    {
        var encoded = JsonSerializer.Serialize(values, JsonOut);
        var pattern = new Regex("(\"" + Regex.Escape(key) + "\"\\s*:\\s*)\\[(?:[^\\]\"\\\\]|\"(?:[^\"\\\\]|\\\\.)*\")*\\]", RegexOptions.Singleline);
        if (pattern.IsMatch(text)) return pattern.Replace(text, m => m.Groups[1].Value + encoded, 1);

        var lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith("//")) continue;
            int brace = lines[i].IndexOf('{');
            if (brace < 0) continue;
            lines[i] = lines[i][..(brace + 1)] + $"\n  \"{key}\": {encoded}," + lines[i][(brace + 1)..];
            return string.Join('\n', lines);
        }
        return "{\n  \"" + key + "\": " + encoded + "\n}\n";
    }

    // ------------------------------------------------------------------ Helpers

    void SetStatus(string text) => _statusLabel.Text = text;

    static List<string> SplitCsv(string text) =>
        text.Split(new[] { ',', ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    static string ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : "";

    static List<string> ReadArray(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var v)) return new List<string>();
        if (v.ValueKind == JsonValueKind.String)
        {
            var s = (v.GetString() ?? "").Trim();
            return s.Length > 0 ? new List<string> { s } : new List<string>();
        }
        if (v.ValueKind != JsonValueKind.Array) return new List<string>();
        return v.EnumerateArray()
            .Where(x => x.ValueKind == JsonValueKind.String)
            .Select(x => (x.GetString() ?? "").Trim())
            .Where(x => x.Length > 0)
            .ToList();
    }
}
