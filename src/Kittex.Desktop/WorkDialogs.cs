using System.Globalization;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Kittex.Core;

namespace Kittex.Desktop;

internal sealed record WorkTaskDialogInput(
    string Title,
    bool BindToCurrentThread,
    IReadOnlyList<WorkStepDraft> InitialSteps);

internal sealed record WorkStepDialogInput(
    string Title,
    WorkStepKind Kind,
    string? TargetPath,
    string Description,
    string? OperationId);

internal sealed record WorkGrantDialogInput(
    WorkCapability Capability,
    WorkGrantScopeKind ScopeKind,
    WorkGrantDecision Decision,
    string ScopePath,
    string? OperationId,
    string Reason);

internal sealed record WorkStageDialogInput(
    string RelativePath,
    string ProposedContent,
    string? OperationId);

internal sealed record WorkCommandPreviewDialogInput(
    string Executable,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    string ExpectedEffects,
    int TimeoutMs,
    int MaxOutputBytes);

internal static class WorkDialogs
{
    public static async Task<WorkTaskDialogInput?> ShowCreateWorkTaskDialogAsync(
        Window owner,
        string projectName,
        string? threadTitle)
    {
        var dialog = new ChatDialog("New Work task", width: 520, artVariant: KittexArtVariant.RosehipCluster);
        dialog.AddText($"Project: {projectName}");

        var titleInput = new TextBox
        {
            PlaceholderText = "e.g. Review notes and update release checklist",
            MaxLength = 200
        };
        AutomationProperties.SetName(titleInput, "Work task title");
        dialog.AddField("Task title", titleInput);

        var stepsInput = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 88,
            MaxHeight = 160,
            PlaceholderText = "Optional initial steps (one per line, e.g. 'Read notes.md')"
        };
        AutomationProperties.SetName(stepsInput, "Initial plan steps");
        dialog.AddField("Initial steps (optional, one per line)", stepsInput);

        var bindCheck = new CheckBox
        {
            Content = string.IsNullOrWhiteSpace(threadTitle)
                ? "Link to active conversation"
                : $"Link to conversation “{threadTitle}”",
            IsChecked = true,
            FontSize = 12
        };
        AutomationProperties.SetName(bindCheck, "Link task to active conversation");
        dialog.AddControl(bindCheck);

        dialog.AddCancel();
        var createBtn = dialog.AddButton("Create task", primary: true);
        createBtn.IsEnabled = false;
        titleInput.TextChanged += (_, _) =>
            createBtn.IsEnabled = !string.IsNullOrWhiteSpace(titleInput.Text);

        createBtn.Click += (_, _) =>
        {
            string title = (titleInput.Text ?? "").Trim();
            if (title.Length == 0)
                return;

            var drafts = new List<WorkStepDraft>();
            string rawSteps = stepsInput.Text ?? "";
            foreach (string rawLine in rawSteps.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = rawLine.Trim();
                if (trimmed.Length == 0)
                    continue;
                drafts.Add(new WorkStepDraft(trimmed));
            }

            dialog.Close(new WorkTaskDialogInput(
                Title: title,
                BindToCurrentThread: bindCheck.IsChecked == true,
                InitialSteps: drafts));
        };

        dialog.Opened += (_, _) => titleInput.Focus();
        return await dialog.ShowDialog<WorkTaskDialogInput?>(owner);
    }

    public static async Task<WorkStepDialogInput?> ShowWorkStepEditorDialogAsync(
        Window owner,
        WorkStep? existing)
    {
        var dialog = new ChatDialog(existing is null ? "Add plan step" : "Edit pending plan step", width: 520);

        var titleInput = new TextBox
        {
            Text = existing?.Title ?? "",
            PlaceholderText = "Describe the step action",
            MaxLength = 240
        };
        AutomationProperties.SetName(titleInput, "Step title");
        dialog.AddField("Step title", titleInput);

        var kindCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(kindCombo, "Step kind");
        (string Label, WorkStepKind Kind)[] kinds =
        [
            ("Plan / Note", WorkStepKind.Note),
            ("Scoped Read", WorkStepKind.Read),
            ("Scoped Search", WorkStepKind.Search),
            ("Staged File Write", WorkStepKind.Write),
            ("Local Command", WorkStepKind.Command)
        ];
        int selectedKindIdx = 0;
        for (int i = 0; i < kinds.Length; i++)
        {
            var item = new ComboBoxItem { Content = kinds[i].Label, Tag = kinds[i].Kind };
            AutomationProperties.SetName(item, kinds[i].Label);
            kindCombo.Items.Add(item);
            if (existing is not null && existing.Kind == kinds[i].Kind)
                selectedKindIdx = i;
        }
        kindCombo.SelectedIndex = selectedKindIdx;
        dialog.AddField("Step kind", kindCombo);

        var targetInput = new TextBox
        {
            Text = existing?.TargetPath ?? "",
            PlaceholderText = "Optional relative workspace path (e.g. notes.md or src)",
            MaxLength = 320
        };
        AutomationProperties.SetName(targetInput, "Step target path");
        dialog.AddField("Target path (optional)", targetInput);

        var descInput = new TextBox
        {
            Text = existing?.Description ?? "",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 64,
            MaxHeight = 130,
            PlaceholderText = "Optional details or verification criteria",
            MaxLength = 1000
        };
        AutomationProperties.SetName(descInput, "Step description");
        dialog.AddField("Description (optional)", descInput);

        var opIdInput = new TextBox
        {
            Text = existing?.OperationId ?? "",
            IsReadOnly = existing is not null,
            PlaceholderText = "Auto-generated if left blank",
            MaxLength = 120
        };
        AutomationProperties.SetName(opIdInput, "Operation ID");
        dialog.AddField(existing is null ? "Operation ID (optional)" : "Operation ID", opIdInput);

        dialog.AddCancel();
        var saveBtn = dialog.AddButton(existing is null ? "Add step" : "Save step", primary: true);
        saveBtn.IsEnabled = !string.IsNullOrWhiteSpace(titleInput.Text);
        titleInput.TextChanged += (_, _) =>
            saveBtn.IsEnabled = !string.IsNullOrWhiteSpace(titleInput.Text);

        saveBtn.Click += (_, _) =>
        {
            string title = (titleInput.Text ?? "").Trim();
            if (title.Length == 0)
                return;

            WorkStepKind chosenKind = (kindCombo.SelectedItem as ComboBoxItem)?.Tag is WorkStepKind k
                ? k
                : WorkStepKind.Note;
            string? target = string.IsNullOrWhiteSpace(targetInput.Text) ? null : targetInput.Text.Trim();
            string desc = (descInput.Text ?? "").Trim();
            string? opId = string.IsNullOrWhiteSpace(opIdInput.Text) ? null : opIdInput.Text.Trim();

            dialog.Close(new WorkStepDialogInput(
                Title: title,
                Kind: chosenKind,
                TargetPath: target,
                Description: desc,
                OperationId: opId));
        };

        dialog.Opened += (_, _) =>
        {
            titleInput.Focus();
            if (existing is not null)
                titleInput.SelectAll();
        };
        return await dialog.ShowDialog<WorkStepDialogInput?>(owner);
    }

    public static async Task<WorkGrantDialogInput?> ShowRecordGrantDialogAsync(
        Window owner,
        string projectName,
        WorkCapability defaultCapability = WorkCapability.Read,
        string defaultScopePath = ".",
        string? defaultOperationId = null)
    {
        var dialog = new ChatDialog("Record workspace permission grant", width: 520, artVariant: KittexArtVariant.RosehipCluster);
        dialog.AddText($"Project: {projectName}. Grants stay strictly isolated to this project and its resolved workspace folder.");

        var capCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(capCombo, "Permission capability");
        (string Label, WorkCapability Cap)[] caps =
        [
            ("Read files & list directories (read)", WorkCapability.Read),
            ("Search workspace content (search)", WorkCapability.Search),
            ("Commit staged file edits (write)", WorkCapability.Write),
            ("Execute previewed local commands (command)", WorkCapability.Command)
        ];
        int capIdx = 0;
        for (int i = 0; i < caps.Length; i++)
        {
            capCombo.Items.Add(new ComboBoxItem { Content = caps[i].Label, Tag = caps[i].Cap });
            if (caps[i].Cap == defaultCapability)
                capIdx = i;
        }
        capCombo.SelectedIndex = capIdx;
        dialog.AddField("Capability", capCombo);

        var scopeKindCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(scopeKindCombo, "Grant scope lifetime");
        scopeKindCombo.Items.Add(new ComboBoxItem { Content = "Scoped project grant (revocable)", Tag = WorkGrantScopeKind.ProjectScope });
        scopeKindCombo.Items.Add(new ComboBoxItem { Content = "Current task only (revocable)", Tag = WorkGrantScopeKind.Task });
        scopeKindCombo.Items.Add(new ComboBoxItem { Content = "One operation only (consumed on use)", Tag = WorkGrantScopeKind.Once });
        scopeKindCombo.SelectedIndex = string.IsNullOrWhiteSpace(defaultOperationId) ? 0 : 2;
        dialog.AddField("Scope kind", scopeKindCombo);

        var decisionCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(decisionCombo, "Grant decision");
        decisionCombo.Items.Add(new ComboBoxItem { Content = "Allow", Tag = WorkGrantDecision.Allow });
        decisionCombo.Items.Add(new ComboBoxItem { Content = "Deny", Tag = WorkGrantDecision.Deny });
        decisionCombo.SelectedIndex = 0;
        dialog.AddField("Decision", decisionCombo);

        var scopePathInput = new TextBox
        {
            Text = string.IsNullOrWhiteSpace(defaultScopePath) ? "." : defaultScopePath,
            PlaceholderText = ". for project root, or relative subpath",
            MaxLength = 300
        };
        AutomationProperties.SetName(scopePathInput, "Scoped workspace path");
        dialog.AddField("Workspace subpath", scopePathInput);

        var opIdInput = new TextBox
        {
            Text = defaultOperationId ?? "",
            PlaceholderText = "Required for one-operation allow grants",
            MaxLength = 120
        };
        AutomationProperties.SetName(opIdInput, "Operation ID");
        dialog.AddField("Operation ID (for one-operation grants)", opIdInput);

        var reasonInput = new TextBox
        {
            PlaceholderText = "Optional audit note",
            MaxLength = 240
        };
        AutomationProperties.SetName(reasonInput, "Grant reason");
        dialog.AddField("Reason (optional)", reasonInput);

        dialog.AddCancel();
        var saveBtn = dialog.AddButton("Record grant", primary: true);
        saveBtn.Click += (_, _) =>
        {
            WorkCapability cap = (capCombo.SelectedItem as ComboBoxItem)?.Tag is WorkCapability c
                ? c
                : WorkCapability.Read;
            WorkGrantScopeKind kind = (scopeKindCombo.SelectedItem as ComboBoxItem)?.Tag is WorkGrantScopeKind k
                ? k
                : WorkGrantScopeKind.ProjectScope;
            WorkGrantDecision dec = (decisionCombo.SelectedItem as ComboBoxItem)?.Tag is WorkGrantDecision d
                ? d
                : WorkGrantDecision.Allow;
            string scopePath = string.IsNullOrWhiteSpace(scopePathInput.Text) ? "." : scopePathInput.Text.Trim();
            string? opId = string.IsNullOrWhiteSpace(opIdInput.Text) ? null : opIdInput.Text.Trim();
            if (kind == WorkGrantScopeKind.Once && dec == WorkGrantDecision.Allow && opId is null)
                opId = "op-" + Guid.NewGuid().ToString("N")[..12];

            dialog.Close(new WorkGrantDialogInput(
                Capability: cap,
                ScopeKind: kind,
                Decision: dec,
                ScopePath: scopePath,
                OperationId: opId,
                Reason: (reasonInput.Text ?? "").Trim()));
        };

        dialog.Opened += (_, _) => scopePathInput.Focus();
        return await dialog.ShowDialog<WorkGrantDialogInput?>(owner);
    }

    public static async Task<WorkStageDialogInput?> ShowStageFileChangeDialogAsync(
        Window owner,
        string? initialPath = null,
        string? initialContent = null)
    {
        var dialog = new ChatDialog("Stage proposed file change", width: 580, maxHeight: 680);
        dialog.AddText("Staging writes proposed bytes to an isolated profile staging file and computes a unified diff against the current source revision without modifying your live workspace file.");

        var pathInput = new TextBox
        {
            Text = initialPath ?? "",
            PlaceholderText = "Relative file path in project (e.g. notes.md or docs/spec.md)",
            MaxLength = 300
        };
        AutomationProperties.SetName(pathInput, "Target relative path");
        dialog.AddField("Target file path", pathInput);

        var contentInput = new TextBox
        {
            Text = initialContent ?? "",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            MinHeight = 170,
            MaxHeight = 280,
            FontFamily = new FontFamily("Consolas, monospace"),
            FontSize = 12,
            PlaceholderText = "Proposed file content…"
        };
        AutomationProperties.SetName(contentInput, "Proposed file content");
        dialog.AddField("Proposed UTF-8 content", contentInput);

        var opIdInput = new TextBox
        {
            PlaceholderText = "Auto-generated if left blank",
            MaxLength = 120
        };
        AutomationProperties.SetName(opIdInput, "Operation ID");
        dialog.AddField("Operation ID (optional)", opIdInput);

        dialog.AddCancel();
        var stageBtn = dialog.AddButton("Stage & review diff", primary: true);
        stageBtn.IsEnabled = !string.IsNullOrWhiteSpace(pathInput.Text);
        pathInput.TextChanged += (_, _) =>
            stageBtn.IsEnabled = !string.IsNullOrWhiteSpace(pathInput.Text);

        stageBtn.Click += (_, _) =>
        {
            string relPath = (pathInput.Text ?? "").Trim();
            if (relPath.Length == 0)
                return;

            string? opId = string.IsNullOrWhiteSpace(opIdInput.Text) ? null : opIdInput.Text.Trim();
            dialog.Close(new WorkStageDialogInput(
                RelativePath: relPath,
                ProposedContent: contentInput.Text ?? "",
                OperationId: opId));
        };

        dialog.Opened += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(pathInput.Text))
                pathInput.Focus();
            else
                contentInput.Focus();
        };
        return await dialog.ShowDialog<WorkStageDialogInput?>(owner);
    }

    public static async Task<WorkCommandPreviewDialogInput?> ShowCommandPreviewDialogAsync(
        Window owner,
        string defaultWorkingDir = ".")
    {
        var dialog = new ChatDialog("Preview bounded local command", width: 560, maxHeight: 680);
        dialog.AddText("Every local command must record its executable, scoped working directory, expected effects, timeout, and output cap before execution.");

        var exeInput = new TextBox
        {
            PlaceholderText = "Executable (e.g. dotnet or cmd.exe)",
            MaxLength = 300
        };
        AutomationProperties.SetName(exeInput, "Command executable");
        dialog.AddField("Executable", exeInput);

        var argsInput = new TextBox
        {
            PlaceholderText = "Optional arguments (e.g. --info or [\"/c\",\"dir\"])",
            MaxLength = 800
        };
        AutomationProperties.SetName(argsInput, "Command arguments");
        dialog.AddField("Arguments (optional)", argsInput);

        var cwdInput = new TextBox
        {
            Text = string.IsNullOrWhiteSpace(defaultWorkingDir) ? "." : defaultWorkingDir,
            PlaceholderText = ". for project root, or relative directory",
            MaxLength = 300
        };
        AutomationProperties.SetName(cwdInput, "Command working directory");
        dialog.AddField("Working directory (within workspace)", cwdInput);

        var effectsInput = new TextBox
        {
            PlaceholderText = "Describe expected side effects (e.g. Read-only SDK version check)",
            MaxLength = 400
        };
        AutomationProperties.SetName(effectsInput, "Expected effects");
        dialog.AddField("Expected effects (required)", effectsInput);

        var limitsGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            ColumnSpacing = 8
        };
        var timeoutInput = new TextBox
        {
            Text = WorkCommandRunner.DefaultTimeoutMs.ToString(CultureInfo.InvariantCulture),
            PlaceholderText = "Timeout ms"
        };
        AutomationProperties.SetName(timeoutInput, "Timeout milliseconds");
        var maxBytesInput = new TextBox
        {
            Text = WorkCommandRunner.DefaultMaxOutputBytes.ToString(CultureInfo.InvariantCulture),
            PlaceholderText = "Max output bytes"
        };
        AutomationProperties.SetName(maxBytesInput, "Maximum output bytes");
        Grid.SetColumn(maxBytesInput, 1);
        limitsGrid.Children.Add(timeoutInput);
        limitsGrid.Children.Add(maxBytesInput);
        dialog.AddField("Bounds: Timeout (ms) & Max output (bytes)", limitsGrid);

        dialog.AddCancel();
        var previewBtn = dialog.AddButton("Create preview", primary: true);
        void SyncButton() =>
            previewBtn.IsEnabled = !string.IsNullOrWhiteSpace(exeInput.Text) &&
                                   !string.IsNullOrWhiteSpace(effectsInput.Text);
        SyncButton();
        exeInput.TextChanged += (_, _) => SyncButton();
        effectsInput.TextChanged += (_, _) => SyncButton();

        previewBtn.Click += (_, _) =>
        {
            string exe = (exeInput.Text ?? "").Trim();
            string effects = (effectsInput.Text ?? "").Trim();
            if (exe.Length == 0 || effects.Length == 0)
                return;

            int timeoutMs = int.TryParse(timeoutInput.Text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedTimeout) && parsedTimeout > 0
                ? parsedTimeout
                : WorkCommandRunner.DefaultTimeoutMs;
            int maxBytes = int.TryParse(maxBytesInput.Text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedMax) && parsedMax > 0
                ? parsedMax
                : WorkCommandRunner.DefaultMaxOutputBytes;

            IReadOnlyList<string> parsedArgs = ParseArgumentsText(argsInput.Text);
            string cwd = string.IsNullOrWhiteSpace(cwdInput.Text) ? "." : cwdInput.Text.Trim();

            dialog.Close(new WorkCommandPreviewDialogInput(
                Executable: exe,
                Arguments: parsedArgs,
                WorkingDirectory: cwd,
                ExpectedEffects: effects,
                TimeoutMs: timeoutMs,
                MaxOutputBytes: maxBytes));
        };

        dialog.Opened += (_, _) => exeInput.Focus();
        return await dialog.ShowDialog<WorkCommandPreviewDialogInput?>(owner);
    }

    private static IReadOnlyList<string> ParseArgumentsText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return [];

        string trimmed = raw.Trim();
        if (trimmed.StartsWith('['))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    var items = new List<string>(doc.RootElement.GetArrayLength());
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        if (el.ValueKind == JsonValueKind.String)
                            items.Add(el.GetString() ?? "");
                    }
                    return items;
                }
            }
            catch (JsonException)
            {
            }
        }

        var list = new List<string>();
        var current = new StringBuilder();
        bool inQuotes = false;
        foreach (char c in trimmed)
        {
            if (c == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    list.Add(current.ToString());
                    current.Clear();
                }
                continue;
            }

            current.Append(c);
        }

        if (current.Length > 0)
            list.Add(current.ToString());

        return list;
    }
}
