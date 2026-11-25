using System.ComponentModel;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Kittex.Core;

namespace Kittex.Desktop;

public partial class MainWindow : Window
{
    private static readonly ChatConnection DemoConnection = new("local-demo", "Local demo", "Scripted");
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _storageGate = new(1);
    private readonly DispatcherTimer _draftTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(220) };
    private readonly List<DiagnosticEvent> _diagnostics = [];
    private readonly List<ChatAttachment> _draftAttachments = [];
    private readonly IChatProvider _demo = new ScriptedChatProvider();
    private readonly string _profileDirectory;
    private ChatStore? _store;
    private ChatThread? _thread;
    private IReadOnlyList<ChatTurn> _completedHistory = [];
    private ReplyStream? _stream;
    private Task _action = Task.CompletedTask;
    private Task<bool> _draftSave = Task.FromResult(true);
    private bool _ready;
    private bool _busy;
    private bool _closing;
    private bool _closeApproved;
    private bool _listUpdating;
    private bool _loadingDraft;
    private bool _draftDirty;
    private bool _hasUserTurn;
    private int _searchGeneration;

    public MainWindow() : this(new HttpClientHandler { AllowAutoRedirect = false }) { }

    internal MainWindow(HttpMessageHandler handler)
    {
        _http = new HttpClient(handler);
        _profileDirectory = Environment.GetEnvironmentVariable("KITTEX_PROFILE_DIR") is { Length: > 0 } directory
            ? Path.GetFullPath(directory)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Kittex");
        InitializeComponent();
        _draftTimer.Tick += (_, _) => QueueDraftSave();
        _searchTimer.Tick += (_, _) =>
        {
            _searchTimer.Stop();
            _ = SearchAsync();
        };
        AddHandler(KeyDownEvent, HandleKeyDown, RoutingStrategies.Tunnel);
        Opened += (_, _) => StartAction(InitializeProfileAsync);
        Closing += CloseRequested;
        NetworkChange.NetworkAvailabilityChanged += NetworkChanged;
        RefreshControls();
    }

    private Task<T> InStorageAsync<T>(Func<T> operation) => Task.Run(async () =>
    {
        await _storageGate.WaitAsync();
        try
        {
            return operation();
        }
        finally
        {
            _storageGate.Release();
        }
    });

    private Task InStorageAsync(Action operation) => InStorageAsync(() =>
    {
        operation();
        return true;
    });

    private async Task InitializeProfileAsync()
    {
        _store = await InStorageAsync(() =>
        {
            Directory.CreateDirectory(_profileDirectory);
            return new ChatStore(Path.Combine(_profileDirectory, "conversations.db"));
        });

        await LoadConnectionsAsync();

        var thread = await InStorageAsync(() => _store.ListThreads().FirstOrDefault() ?? _store.CreateThread());
        await LoadThreadAsync(thread);
        await RefreshThreadListAsync();
        _ready = true;
        FocusComposer();
    }

    private void StartAction(Func<Task> action)
    {
        if (_busy || _closing)
            return;

        _action = RunActionAsync(action);
    }

    private async Task RunActionAsync(Func<Task> action)
    {
        _busy = true;
        RefreshControls();
        try
        {
            await action();
        }
        catch (Exception)
        {
            var message = _ready
                ? "Kittex couldn’t finish that action. Check that this profile is writable and try again."
                : "Kittex couldn’t open this profile. Close any other Kittex window using it and reopen the app.";
            ShowNotice(message, "profile", _ready ? "operation_failed" : "open_failed");
        }
        finally
        {
            _busy = false;
            RefreshControls();
        }
    }

    private void SearchChanged(object? sender, TextChangedEventArgs e)
    {
        _searchGeneration++;
        _searchTimer.Stop();
        if (_ready)
            _searchTimer.Start();
    }

    private async Task SearchAsync()
    {
        try
        {
            await RefreshThreadListAsync();
        }
        catch (Exception)
        {
            ShowNotice("Kittex couldn’t search the saved conversations.", "search", "read_failed");
        }
    }

    private async Task RefreshThreadListAsync()
    {
        if (_store is null || _closing)
            return;

        var query = SearchInput.Text ?? "";
        var generation = ++_searchGeneration;
        var threads = await InStorageAsync(() => _store.ListThreads(query));
        if (generation != _searchGeneration || _closing)
            return;

        _listUpdating = true;
        try
        {
            var selected = _thread?.Id;
            ThreadList.Items.Clear();
            foreach (var thread in threads)
            {
                var item = new ListBoxItem
                {
                    Tag = thread,
                    Content = new TextBlock { Text = thread.Title, TextTrimming = TextTrimming.CharacterEllipsis },
                };
                AutomationProperties.SetName(item, thread.Title);
                ToolTip.SetTip(item, thread.Title);
                ThreadList.Items.Add(item);
                if (thread.Id == selected)
                    ThreadList.SelectedItem = item;
            }
        }
        finally
        {
            _listUpdating = false;
        }

        NoThreads.Text = string.IsNullOrWhiteSpace(query) ? "No saved conversations" : "No matching conversations";
        NoThreads.IsVisible = threads.Count == 0;
    }

    private void ThreadSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_listUpdating && ThreadList.SelectedItem is ListBoxItem { Tag: ChatThread selected }
            && selected.Id != _thread?.Id)
        {
            StartAction(async () =>
            {
                if (!await FlushDraftAsync())
                {
                    await RefreshThreadListAsync();
                    return;
                }

                await StopStreamAsync();
                var current = await InStorageAsync(() => _store!.ListThreads().First(thread => thread.Id == selected.Id));
                ClearNotice();
                await LoadThreadAsync(current);
            });
        }
    }

    private async Task LoadThreadAsync(ChatThread thread)
    {
        var (turns, draftAttachments) = await InStorageAsync(() =>
            (_store!.GetTurns(thread.Id), _store.GetDraftAttachments(thread.Id)));
        _thread = thread;
        _draftAttachments.Clear();
        _draftAttachments.AddRange(draftAttachments);
        _loadingDraft = true;
        try
        {
            Composer.Text = thread.Draft;
            Composer.CaretIndex = thread.Draft.Length;
            _draftDirty = false;
        }
        finally
        {
            _loadingDraft = false;
        }

        ThreadHeading.Text = thread.Title;
        RenderTurns(turns, scrollToEnd: true);
        RenderDraftAttachments();
        if (turns.LastOrDefault() is { Status: "failed", Role: "assistant", Text.Length: 0 })
            ShowNotice("The last reply failed. Select Regenerate reply to try again.");
    }

    private void NewThread(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        if (!await FlushDraftAsync())
            return;

        await StopStreamAsync();
        var thread = await InStorageAsync(() => _store!.CreateThread());
        SearchInput.Text = "";
        ClearNotice();
        await LoadThreadAsync(thread);
        await RefreshThreadListAsync();
        FocusComposer();
    });

    private void RenameThread(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        if (_thread is not { } thread)
            return;

        var input = new TextBox { Text = thread.Title, MaxLength = 150 };
        AutomationProperties.SetName(input, "Conversation title");
        var dialog = new ChatDialog("Rename conversation");
        dialog.AddField("Title", input);
        dialog.AddCancel();
        var rename = dialog.AddButton("Save title", primary: true);
        rename.IsEnabled = !string.IsNullOrWhiteSpace(input.Text);
        input.TextChanged += (_, _) => rename.IsEnabled = !string.IsNullOrWhiteSpace(input.Text);
        rename.Click += (_, _) => dialog.Close(input.Text!.Trim());
        dialog.Opened += (_, _) =>
        {
            input.Focus();
            input.SelectAll();
        };

        if (await dialog.ShowDialog<string?>(this) is { } title)
        {
            await InStorageAsync(() => _store!.RenameThread(thread.Id, title));
            _thread = _thread! with { Title = title };
            ThreadHeading.Text = title;
            await RefreshThreadListAsync();
        }
    });

    private void DeleteThread(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        if (_thread is not { } thread)
            return;

        var dialog = new ChatDialog("Delete conversation?");
        dialog.AddText($"“{thread.Title}” and its messages will be deleted from this profile.");
        dialog.AddCancel();
        var delete = dialog.AddButton("Delete conversation", primary: true);
        delete.Click += (_, _) => dialog.Close(true);
        if (!await dialog.ShowDialog<bool>(this))
            return;

        await StopStreamAsync();
        _draftTimer.Stop();
        await _draftSave;
        var next = await InStorageAsync(() =>
        {
            _store!.DeleteThread(thread.Id);
            return _store.ListThreads().FirstOrDefault() ?? _store.CreateThread();
        });
        ClearNotice();
        SearchInput.Text = "";
        await LoadThreadAsync(next);
        await RefreshThreadListAsync();
        FocusComposer();
    });

    private void AttachFiles(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        if (_thread is not { } thread || _stream is not null)
            return;

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Attach files or images",
            AllowMultiple = true,
            FileTypeFilter =
            [
                new FilePickerFileType("Supported images, PDFs & text")
                {
                    Patterns =
                    [
                        "*.png", "*.jpg", "*.jpeg", "*.gif", "*.webp",
                        "*.pdf", "*.txt", "*.md", "*.csv", "*.json", "*.xml", "*.yaml", "*.yml",
                        "*.log", "*.cs", "*.py", "*.js", "*.ts", "*.html", "*.css", "*.sql", "*.ps1"
                    ]
                },
                FilePickerFileTypes.All
            ]
        });
        if (files.Count == 0 || _closing)
            return;

        var errors = new List<string>();
        var added = 0;
        foreach (var file in files)
        {
            if (_draftAttachments.Count >= ChatAttachmentValidator.MaxAttachmentsPerTurn)
            {
                errors.Add($"Attach at most {ChatAttachmentValidator.MaxAttachmentsPerTurn} files per message.");
                break;
            }

            var validation = await ReadAndValidatePickerFileAsync(file);
            if (!validation.IsValid)
            {
                errors.Add(validation.Error!);
                continue;
            }

            try
            {
                var saved = await InStorageAsync(() => _store!.AddDraftAttachment(thread.Id, validation.Attachment!));
                _draftAttachments.Add(saved);
                added++;
            }
            catch (InvalidOperationException limitError)
            {
                errors.Add(limitError.Message);
                break;
            }
            catch (Exception)
            {
                errors.Add($"Kittex couldn’t save “{file.Name}” to this profile.");
                RecordDiagnostic("attachment", "write_failed");
            }
        }

        RenderDraftAttachments();
        RefreshControls();
        if (errors.Count > 0)
        {
            ShowNotice(string.Join("\n", errors), "attachment", "unsupported_input");
        }
        else if (added > 0)
        {
            ClearNotice();
            RecordDiagnostic("attachment", "added");
        }

        FocusComposer();
    });

    private static async Task<AttachmentValidationResult> ReadAndValidatePickerFileAsync(IStorageFile file)
    {
        if (file.TryGetLocalPath() is { Length: > 0 } localPath)
            return await ChatAttachmentValidator.ValidateFileAsync(localPath).ConfigureAwait(false);

        try
        {
            await using var stream = await file.OpenReadAsync().ConfigureAwait(false);
            const int maxRead = (int)ChatAttachmentValidator.MaxImageBytes + 1;
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            while (true)
            {
                var read = await stream.ReadAsync(chunk.AsMemory(0, Math.Min(chunk.Length, maxRead - (int)buffer.Length)))
                    .ConfigureAwait(false);
                if (read == 0)
                    break;

                buffer.Write(chunk, 0, read);
                if (buffer.Length >= maxRead)
                    return new(null, $"“{file.Name}” exceeds Kittex’s 20 MiB attachment limit.");
            }

            return ChatAttachmentValidator.Validate(file.Name, buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        }
        catch (Exception)
        {
            return new(null, $"Kittex couldn’t read “{file.Name}”.");
        }
    }

    private void RemoveDraftAttachment(ChatAttachment attachment) => StartAction(async () =>
    {
        if (_thread is not { } thread || _stream is not null)
            return;

        try
        {
            await InStorageAsync(() => _store!.RemoveDraftAttachment(thread.Id, attachment.Id));
            _draftAttachments.RemoveAll(item => item.Id == attachment.Id);
            RenderDraftAttachments();
            ClearNotice();
            RecordDiagnostic("attachment", "removed");
        }
        catch (Exception)
        {
            ShowNotice($"Kittex couldn’t remove “{attachment.FileName}”.", "attachment", "remove_failed");
        }

        FocusComposer();
    });

    internal void RenderDraftAttachments()
    {
        if (DraftAttachmentsPanel is null)
            return;

        var connection = SelectedConnection;
        var capabilities = ChatContextInspector.GetCapabilities(connection.Provider, connection.Model);
        DraftAttachmentsPanel.Children.Clear();
        foreach (var attachment in _draftAttachments)
        {
            var issue = (connection.Provider == "local" || connection.Model.Length > 0)
                ? ChatContextInspector.CheckAttachmentCompatibility(connection, capabilities, attachment)
                : null;
            var remove = new Button
            {
                Content = "×",
                FontSize = 12,
                Padding = new Thickness(5, 1),
                MinHeight = 0,
                VerticalAlignment = VerticalAlignment.Center
            };
            remove.Classes.Add("quiet");
            AutomationProperties.SetName(remove, $"Remove {attachment.FileName}");
            remove.IsEnabled = _ready && !_busy && !_closing && _stream is null;
            var target = attachment;
            remove.Click += (_, _) => RemoveDraftAttachment(target);

            var label = new TextBlock
            {
                Text = $"{attachment.FileName} · {ChatAttachmentValidator.FormatSize(attachment.ByteLength)}",
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 270
            };
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Children = { label, remove }
            };
            var chip = new Border
            {
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                BorderBrush = Palette(issue is null ? "Rule" : "Ink"),
                Background = Palette(issue is null ? "Sidebar" : "Blush"),
                Padding = new Thickness(8, 2, 4, 2),
                Margin = new Thickness(0, 0, 6, 4),
                Child = row
            };
            ToolTip.SetTip(chip, issue ?? $"{attachment.FileName} ({attachment.MediaType})");
            DraftAttachmentsPanel.Children.Add(chip);
        }

        DraftAttachmentsPanel.IsVisible = _draftAttachments.Count > 0;
    }

    private void DraftChanged(object? sender, TextChangedEventArgs e)
    {
        RefreshControls();
        if (_loadingDraft || _thread is null || _closing)
            return;

        _draftDirty = true;
        _draftTimer.Stop();
        _draftTimer.Start();
    }

    private void QueueDraftSave()
    {
        _draftTimer.Stop();
        if (!_draftDirty || _thread is not { } thread)
            return;

        var draft = Composer.Text ?? "";
        _draftDirty = false;
        _draftSave = SaveDraftAsync(_draftSave, thread.Id, draft);
    }

    private async Task<bool> SaveDraftAsync(Task<bool> previous, string threadId, string draft)
    {
        await previous;
        try
        {
            await InStorageAsync(() => _store!.SaveDraft(threadId, draft));
            return true;
        }
        catch (Exception)
        {
            if (_thread?.Id == threadId && Composer.Text == draft)
                _draftDirty = true;
            ShowNotice("Your draft couldn’t be saved. Your text is still in the message editor.", "draft", "write_failed");
            return false;
        }
    }

    private Task<bool> FlushDraftAsync()
    {
        QueueDraftSave();
        return _draftSave;
    }

    private void Send(object? sender, RoutedEventArgs e) => StartAction(() => StartReplyAsync(regenerate: false));

    private void Regenerate(object? sender, RoutedEventArgs e) => StartAction(() => StartReplyAsync(regenerate: true));

    private async Task StartReplyAsync(bool regenerate)
    {
        if (_thread is not { } thread || _stream is not null)
            return;

        var text = Composer.Text ?? "";
        if (!regenerate && string.IsNullOrWhiteSpace(text) && _draftAttachments.Count == 0)
            return;
        if (regenerate && !_hasUserTurn)
            return;

        var connection = SelectedConnection;
        var evaluation = regenerate
            ? await InStorageAsync(() => ChatContextInspector.Evaluate(connection, _store!.GetPromptHistory(thread.Id), "", []))
            : ChatContextInspector.Evaluate(connection, _completedHistory, text, _draftAttachments);
        if (evaluation.HasBlockingIssues)
        {
            ShowNotice(string.Join("\n", evaluation.BlockingIssues), "context", "blocked_before_send");
            return;
        }

        _draftTimer.Stop();
        var approved = false;
        try
        {
            approved = await ApproveReplyAsync(thread.Id, connection, regenerate, evaluation);
        }
        finally
        {
            if (!approved && _draftDirty && !_closing)
                _draftTimer.Start();
        }
        if (!approved || _closing)
            return;

        var provider = await PrepareProviderAsync(connection);
        if (provider is null || _closing || !await FlushDraftAsync() || _closing)
        {
            if (_draftDirty && !_closing)
                _draftTimer.Start();
            return;
        }

        ChatTurn reply;
        try
        {
            reply = await InStorageAsync(() => regenerate
                ? _store!.BeginRegeneration(thread.Id, connection)
                : _store!.BeginReply(thread.Id, text, connection));
        }
        catch (Exception)
        {
            ShowNotice("This reply couldn’t be started because the conversation couldn’t be saved. Your message is still available.", "conversation", "write_failed");
            return;
        }

        ClearNotice();
        if (!regenerate)
        {
            _draftDirty = false;
            _draftAttachments.Clear();
            RenderDraftAttachments();
            _thread = thread with { Draft = "" };
            _loadingDraft = true;
            try
            {
                Composer.Clear();
            }
            finally
            {
                _loadingDraft = false;
            }
        }

        var stream = new ReplyStream(reply.Id);
        _stream = stream;
        if (_closing)
            stream.Cancel.Cancel();
        stream.Work = RunReplyAsync(stream, thread.Id, provider, connection, regenerate);
        RefreshControls();
        FocusComposer();
    }

    private async Task<bool> ApproveReplyAsync(
        string threadId,
        ChatConnection connection,
        bool regenerate,
        ChatContextEvaluation evaluation)
    {
        var (latestAttempt, history) = await InStorageAsync(() =>
        {
            var turns = _store!.GetTurns(threadId);
            return (turns.LastOrDefault(), regenerate
                ? _store.GetPromptHistory(threadId)
                : turns.Where(turn => turn.Status == "complete").ToArray());
        });
        bool UsesDifferentAccount(ChatTurn? turn) => turn is not null &&
            (turn.ConnectionId != connection.Id || turn.Provider != connection.Provider ||
             turn.CredentialRevision != connection.CredentialRevision);
        var changingAccount = connection.Provider != "local" &&
            (UsesDifferentAccount(latestAttempt) || UsesDifferentAccount(history.LastOrDefault()));
        if (!changingAccount && !evaluation.HasOmittedHistory)
            return true;

        var dialog = new ChatDialog(changingAccount ? "Share conversation history?" : "Continue with omitted attachments?");
        if (changingAccount)
        {
            var count = history.Count;
            dialog.AddText(
                $"Kittex will send {count} saved {(count == 1 ? "message" : "messages")}{(regenerate ? "" : " and your new message")} to {ProviderName(connection.Provider)}.");

            var outboundAttachments = ChatContextInspector.PrepareHistory(connection, history)
                .SelectMany(turn => turn.Attachments)
                .Concat(regenerate ? [] : _draftAttachments)
                .Select(item => item.FileName)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (outboundAttachments.Length > 0)
                dialog.AddText($"Attachments leaving this device: {string.Join(", ", outboundAttachments)}");
        }

        if (evaluation.HasOmittedHistory)
        {
            var omittedNames = string.Join(", ",
                evaluation.OmittedHistoryAttachments.Select(item => item.Attachment.FileName).Distinct(StringComparer.Ordinal));
            var targetLabel = connection.Provider == "local" ? "Local demo" : connection.Model;
            dialog.AddText(
                $"“{targetLabel}” cannot accept {evaluation.OmittedHistoryAttachments.Count} earlier {(evaluation.OmittedHistoryAttachments.Count == 1 ? "attachment" : "attachments")} ({omittedNames}). Kittex will omit the binary data and include a text note instead.");
        }

        if (changingAccount)
        {
            var workspace = connection.WorkspaceId is { } id ? $"\nWorkspace: {id}" : "";
            dialog.AddText($"Account: {connection.DisplayName}\nModel: {connection.Model}{workspace}\nThe selected API account may incur charges.");
        }

        dialog.AddCancel();
        var actionLabel = changingAccount
            ? (regenerate ? "Share and regenerate" : "Share and send")
            : (regenerate ? "Continue and regenerate" : "Continue and send");
        var send = dialog.AddButton(actionLabel, primary: true);
        send.Click += (_, _) => dialog.Close(true);
        return await dialog.ShowDialog<bool>(this);
    }

    private async Task RunReplyAsync(ReplyStream stream, string threadId, IChatProvider provider, ChatConnection connection, bool regenerate)
    {
        var text = new StringBuilder();
        var snapshotText = "";
        var displayedLength = 0;
        var savedLength = 0;
        TokenUsage? usage = null;
        TokenUsage? displayedUsage = null;
        TokenUsage? savedUsage = null;
        var checkpoint = Task.FromResult(true);
        var status = "complete";
        var recordedStatus = "";
        string? userMessage = null;
        MessageCard? display = null;
        var renderTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(24) };
        var checkpointTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(240) };

        string Snapshot()
        {
            if (snapshotText.Length != text.Length)
                snapshotText = text.ToString();
            return snapshotText;
        }

        void Render()
        {
            if (displayedLength == text.Length && displayedUsage == usage)
                return;

            var follow = IsFollowingTranscript();
            display?.Update(Snapshot(), "streaming", usage);
            displayedLength = text.Length;
            displayedUsage = usage;
            if (follow)
                ScrollTranscriptToEnd();
        }

        async Task<bool> TryCheckpointAsync(string output, TokenUsage? reportedUsage)
        {
            try
            {
                await InStorageAsync(() => _store!.UpdateReply(stream.Id, output, "streaming", reportedUsage));
                savedLength = output.Length;
                savedUsage = reportedUsage;
                return true;
            }
            catch (Exception)
            {
                stream.Cancel.Cancel();
                return false;
            }
        }

        void Checkpoint()
        {
            if ((savedLength != text.Length || savedUsage != usage) && checkpoint.IsCompletedSuccessfully && checkpoint.Result)
                checkpoint = TryCheckpointAsync(Snapshot(), usage);
        }

        renderTimer.Tick += (_, _) => Render();
        checkpointTimer.Tick += (_, _) => Checkpoint();
        var first = true;
        try
        {
            var snapshot = await InStorageAsync(() =>
                (Thread: _store!.ListThreads().First(thread => thread.Id == threadId),
                 Turns: _store.GetTurns(threadId), Prompt: _store.GetPromptHistory(threadId)));
            _thread = snapshot.Thread;
            ThreadHeading.Text = snapshot.Thread.Title;
            display = RenderTurns(snapshot.Turns, scrollToEnd: true);
            await RefreshThreadListAsync();

            var outboundPrompt = ChatContextInspector.PrepareHistory(connection, snapshot.Prompt);
            renderTimer.Start();
            checkpointTimer.Start();
            stream.Cancel.Token.ThrowIfCancellationRequested();
            await foreach (var chunk in provider.StreamAsync(connection, outboundPrompt, stream.Cancel.Token)
                               .WithCancellation(stream.Cancel.Token))
            {
                text.Append(chunk.Delta);
                if (chunk.Usage is { } reported)
                    usage = new TokenUsage(reported.InputTokens ?? usage?.InputTokens, reported.OutputTokens ?? usage?.OutputTokens);
                if (first)
                {
                    first = false;
                    Render();
                    Checkpoint();
                }
            }

            if (status == "complete")
                stream.Cancel.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (stream.Cancel.IsCancellationRequested)
        {
            status = "interrupted";
        }
        catch (OpenAiChatException error)
        {
            status = error.Category is OpenAiChatError.Transport or OpenAiChatError.Incomplete ? "interrupted" : "failed";
            recordedStatus = error.Category.ToString();
            userMessage = error.Message;
        }
        catch (ProviderServiceException error)
        {
            status = error.Kind is ProviderErrorKind.Unavailable or ProviderErrorKind.Incomplete ? "interrupted" : "failed";
            recordedStatus = error.Kind.ToString();
            userMessage = error.Message;
        }
        catch (HttpRequestException)
        {
            status = "interrupted";
            recordedStatus = "connection_interrupted";
            userMessage = "The connection was interrupted. Any received text is kept in the conversation.";
        }
        catch (IOException) when (ReferenceEquals(provider, _demo))
        {
            status = "interrupted";
            recordedStatus = "connection_interrupted";
            userMessage = "The local demo simulated a disconnect. Any received text is kept in the conversation.";
        }
        catch (Exception)
        {
            status = "failed";
            recordedStatus = "reply_failed";
            userMessage = "The reply could not continue. You can select Regenerate reply to try again.";
        }
        finally
        {
            renderTimer.Stop();
            checkpointTimer.Stop();
            if (!await checkpoint)
            {
                status = "interrupted";
                recordedStatus = "write_failed";
                userMessage = "Kittex stopped this reply because it couldn’t save a checkpoint.";
            }

            var output = Snapshot();
            try
            {
                await InStorageAsync(() => _store!.UpdateReply(stream.Id, output, status, usage));
            }
            catch (Exception)
            {
                status = "interrupted";
                recordedStatus = "write_failed";
                userMessage = "Kittex couldn’t finish saving this reply. Copy any text you need before leaving this conversation.";
            }

            display?.Update(output, status, usage);
            if (display is null || status == "complete")
            {
                try
                {
                    var turns = await InStorageAsync(() => _store!.GetTurns(threadId));
                    if (display is null || regenerate)
                        RenderTurns(turns, scrollToEnd: IsFollowingTranscript());
                    else
                        _completedHistory = turns.Where(turn => turn.Status == "complete").ToArray();
                }
                catch (Exception)
                {
                    userMessage = "Kittex couldn’t refresh the saved conversation.";
                    recordedStatus = "read_failed";
                }
            }

            if (userMessage is not null)
                ShowNotice(userMessage, "reply", recordedStatus);
            else
                RecordDiagnostic("reply", status);

            _stream = null;
            stream.Cancel.Dispose();
            RefreshControls();
        }
    }

    private void Stop(object? sender, RoutedEventArgs e) => _stream?.Cancel.Cancel();

    private async Task StopStreamAsync()
    {
        if (_stream is { } stream)
        {
            stream.Cancel.Cancel();
            await stream.Work;
        }
    }

    private void NetworkChanged(object? sender, NetworkAvailabilityEventArgs e) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (!_closing)
                RefreshControls();
        });

    private void RefreshControls()
    {
        if (Composer is null || ConnectionState is null || ConnectionPicker is null)
            return;

        var available = _ready && !_closing && !_busy;
        var threadAvailable = available && _thread is not null;
        var connection = SelectedConnection;
        var paid = connection.Provider != "local";
        var streaming = _stream is not null;
        var configured = !paid || HasKey(connection.Id) && connection.Model.Length > 0;
        var workspace = connection.WorkspaceId is { } id ? $" · workspace {id}" : "";
        var evaluation = ChatContextInspector.Evaluate(connection, _completedHistory, Composer.Text ?? "", _draftAttachments);
        var regenerateEvaluation = _hasUserTurn
            ? ChatContextInspector.Evaluate(connection, _completedHistory, "", [])
            : evaluation;

        ConnectionState.Text = !paid ? "Scripted · runs on this device"
            : !configured ? $"{ProviderName(connection.Provider)} · set up your API key and model"
            : !NetworkInterface.GetIsNetworkAvailable() ? $"{connection.Model}{workspace} · offline · API billing applies"
            : $"{connection.Model}{workspace} · API billing applies";
        ToolTip.SetTip(ConnectionState, ConnectionState.Text);

        if (ContextPreviewPanel is not null && ContextPreview is not null)
        {
            var previewText = !streaming && (_thread is not null) ? evaluation.BuildPreviewMessage() : "";
            ContextPreview.Text = previewText;
            ContextPreviewPanel.IsVisible = previewText.Length > 0;
        }

        if (_draftAttachments.Count > 0)
            RenderDraftAttachments();

        var hasMessageInput = !string.IsNullOrWhiteSpace(Composer.Text) || _draftAttachments.Count > 0;
        Composer.IsEnabled = threadAvailable;
        if (AttachButton is not null)
            AttachButton.IsEnabled = threadAvailable && !streaming && _draftAttachments.Count < ChatAttachmentValidator.MaxAttachmentsPerTurn;
        ThreadList.IsEnabled = available;
        NewThreadButton.IsEnabled = available;
        ConnectionPicker.IsEnabled = available && !streaming;
        ModelPicker.IsEnabled = available && !streaming;
        ConnectionButton.IsEnabled = available && !streaming;
        SearchInput.IsEnabled = available;
        RenameButton.IsVisible = _thread is not null;
        RenameButton.IsEnabled = threadAvailable;
        DeleteButton.IsVisible = _thread is not null;
        DeleteButton.IsEnabled = threadAvailable;
        RegenerateButton.IsVisible = _hasUserTurn;
        RegenerateButton.IsEnabled = threadAvailable && !streaming && configured && !regenerateEvaluation.HasBlockingIssues;
        SendButton.IsVisible = !streaming;
        SendButton.IsEnabled = threadAvailable && !streaming && configured && hasMessageInput && !evaluation.HasBlockingIssues;
        StopButton.IsVisible = streaming;
        StopButton.IsEnabled = streaming && !_closing;
    }

    private void HandleKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _stream is { } stream)
        {
            stream.Cancel.Cancel();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.Control && Composer.IsFocused && SendButton.IsEnabled)
        {
            StartAction(() => StartReplyAsync(regenerate: false));
            e.Handled = true;
        }
    }

    private void FocusComposer() =>
        Dispatcher.UIThread.Post(() =>
        {
            if (Composer.IsEnabled)
                Composer.Focus();
        });

    private MessageCard? RenderTurns(IReadOnlyList<ChatTurn> turns, bool scrollToEnd)
    {
        MessageCards.Children.Clear();
        MessageCard? current = null;
        foreach (var turn in turns)
        {
            var card = new MessageCard(turn, CopyReplyAsync);
            MessageCards.Children.Add(card);
            if (turn.Id == _stream?.Id)
                current = card;
        }

        _completedHistory = turns.Where(turn => turn.Status == "complete").ToArray();
        _hasUserTurn = turns.Any(turn => turn.Role == "user");
        Transcript.IsVisible = turns.Count > 0;
        Welcome.IsVisible = turns.Count == 0;
        if (scrollToEnd)
            ScrollTranscriptToEnd();
        return current;
    }

    private bool IsFollowingTranscript() =>
        Transcript.Extent.Height - Transcript.Viewport.Height - Transcript.Offset.Y < 36;

    private void ScrollTranscriptToEnd() =>
        Dispatcher.UIThread.Post(Transcript.ScrollToEnd, DispatcherPriority.Loaded);

    private async Task CopyReplyAsync(string reply)
    {
        try
        {
            if (Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(reply);
                if (_stream is null && !NoticePanel.IsVisible)
                    ShowNotice("Reply copied.");
            }
        }
        catch (Exception)
        {
            ShowNotice("Kittex couldn’t access the clipboard.", "clipboard", "write_failed");
        }
    }

    private void OpenPlan(object? sender, RoutedEventArgs e)
    {
        var plan = Path.Combine(AppContext.BaseDirectory, "docs", "development-plan.html");
        if (File.Exists(plan))
        {
            try
            {
                using var browser = Process.Start(new ProcessStartInfo(plan) { UseShellExecute = true });
                return;
            }
            catch (Win32Exception)
            {
                ShowNotice("Kittex couldn’t open the bundled development plan.", "plan", "open_failed");
                return;
            }
        }

        ShowNotice("The bundled development plan is missing.", "plan", "not_found");
    }

    private void ShowNotice(string message, string? action = null, string status = "")
    {
        if (action is not null)
            RecordDiagnostic(action, status);
        Notice.Text = message;
        NoticePanel.IsVisible = true;
    }

    private void ClearNotice()
    {
        Notice.Text = null;
        NoticePanel.IsVisible = false;
    }

    private void RecordDiagnostic(string action, string status)
    {
        if (_diagnostics.Count == 30)
            _diagnostics.RemoveAt(0);
        _diagnostics.Add(new DiagnosticEvent(DateTimeOffset.UtcNow, action, status));
    }

    private void ExportDiagnostics(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export diagnostics",
            SuggestedFileName = "kittex-diagnostics.json",
            DefaultExtension = "json",
            FileTypeChoices = [new FilePickerFileType("JSON file") { Patterns = ["*.json"] }],
        });
        if (file is null)
            return;

        try
        {
            await using var output = await file.OpenWriteAsync();
            output.SetLength(0);
            await JsonSerializer.SerializeAsync(output, new
            {
                Version = typeof(MainWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                          ?.Split('+')[0],
                Events = _diagnostics.ToArray(),
            });
            ShowNotice("Diagnostics saved.");
        }
        catch (Exception)
        {
            ShowNotice("Kittex couldn’t save the diagnostic file.", "diagnostics", "write_failed");
        }
    });

    private async void CloseRequested(object? sender, WindowClosingEventArgs e)
    {
        if (_closeApproved)
            return;

        e.Cancel = true;
        if (_closing)
            return;

        _closing = true;
        RefreshControls();
        _searchTimer.Stop();
        _stream?.Cancel.Cancel();
        await _action;
        await StopStreamAsync();

        if (!await FlushDraftAsync())
        {
            var dialog = new ChatDialog("Draft couldn’t be saved");
            dialog.AddText("Your draft is still in the message editor.");
            dialog.AddCancel("Keep editing");
            var discard = dialog.AddButton("Close without saving");
            discard.Click += (_, _) => dialog.Close(true);
            if (!await dialog.ShowDialog<bool>(this))
            {
                _closing = false;
                RefreshControls();
                return;
            }
        }

        NetworkChange.NetworkAvailabilityChanged -= NetworkChanged;
        await InStorageAsync(() => _store?.Dispose());
        _http.Dispose();
        _closeApproved = true;
        Close();
    }

    private sealed class ReplyStream(string id)
    {
        public string Id { get; } = id;
        public CancellationTokenSource Cancel { get; } = new();
        public Task Work { get; set; } = Task.CompletedTask;
    }

    private sealed record DiagnosticEvent(DateTimeOffset Timestamp, string Action, string Status);

    internal static IBrush Palette(string resource) =>
        (IBrush)Application.Current!.Resources[resource]!;
}
