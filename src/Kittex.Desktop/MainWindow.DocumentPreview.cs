using System.Globalization;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Kittex.Core;

namespace Kittex.Desktop;

public partial class MainWindow
{
    private static readonly HashSet<string> ExtraPreviewEligibleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".docx", ".xlsx", ".pptx", ".pdf",
        ".md", ".markdown", ".csv", ".tsv",
        ".json", ".jsonl", ".xml", ".yaml", ".yml", ".toml", ".txt", ".log"
    };

    private DocumentWorkerClient? _documentWorker;
    private ChatArtifactCoordinator? _chatArtifactCoordinator;

    private ArtifactRecord? _docPreviewArtifact;
    private IReadOnlyList<ArtifactRevisionRecord> _docPreviewRevisions = [];
    private int _docPreviewActiveRevision = 1;
    private EphemeralPreviewSource? _docPreviewSource;
    private byte[] _docPreviewCurrentBytes = [];
    private ArtifactPreviewModel? _docPreviewModel;
    private IReadOnlyList<byte[]> _docPreviewPagePngs = [];
    private IReadOnlyList<ArtifactAnnotation> _docPreviewAnnotations = [];

    private static readonly double[] PdfZoomSteps = [0.5, 0.75, 1.0, 1.25, 1.5, 1.75, 2.0, 2.5, 3.0];

    private int _docPreviewActiveDocxParagraphIndex;
    private int _docPreviewActiveXlsxSheetIndex;
    private int _docPreviewActivePptxSlide = 1;
    private int _docPreviewLoadedPptxSlideNumber;
    private string? _docPreviewLoadedPptxTitle;
    private string? _docPreviewLoadedPptxBodyText;
    private string? _docPreviewLoadedPptxNotes;
    private int _docPreviewActivePdfPage = 1;
    private bool _docPreviewTextSourceMode;
    private PreviewZoomMode _docPreviewZoomMode = PreviewZoomMode.FitWidth;
    private double _docPreviewExplicitZoom = 1.0;
    private double _docPreviewComputedZoom = 1.0;
    private PreviewActiveDrawer _docPreviewActiveDrawer = PreviewActiveDrawer.None;
    private bool _docPreviewShowExtractedPdfText;

    private ArtifactAnchorKind _docPreviewSelectedAnchorKind = ArtifactAnchorKind.Paragraph;
    private string? _docPreviewSelectedAnchorRef;
    private string? _docPreviewSelectedText;

    private Bitmap? _docPreviewPdfBitmap;
    private readonly List<Bitmap> _docPreviewPptxBitmaps = [];
    private bool _updatingDocPreviewPickers;

    private sealed record EphemeralPreviewSource(
        string ProvenanceBadge,
        string Title,
        string FileName,
        string MediaType,
        byte[] Bytes,
        string? SourceAssetId,
        string? SourcePath,
        ExternalCitationRecord? Citation = null);

    internal ArtifactRecord? CurrentDocumentPreviewArtifact => _docPreviewArtifact;
    internal int CurrentDocumentPreviewRevisionNumber => _docPreviewActiveRevision;
    internal ArtifactPreviewModel? CurrentDocumentPreviewModel => _docPreviewModel;
    internal IReadOnlyList<ArtifactAnnotation> CurrentDocumentPreviewAnnotations => _docPreviewAnnotations;
    internal bool IsDocumentWorkerInitialized => _documentWorker is not null;
    internal DocumentWorkerClient? DocumentWorkerForSelfCheck => EnsureDocumentWorkerClient();
    internal PreviewZoomMode CurrentDocumentPreviewZoomMode => _docPreviewZoomMode;
    internal double CurrentDocumentPreviewZoomFactor => _docPreviewComputedZoom;
    internal PreviewActiveDrawer CurrentDocumentPreviewDrawer => _docPreviewActiveDrawer;
    internal int ActivePdfPageNumberForSelfCheck => _docPreviewActivePdfPage;

    internal void ShowDocumentPreviewSurfaceOnUi()
    {
        if (RawFilePreviewHostGrid is not null)
            RawFilePreviewHostGrid.IsVisible = false;
        if (AutomationPreviewHostGrid is not null)
            AutomationPreviewHostGrid.IsVisible = false;
        if (DocPreviewHostGrid is not null)
            DocPreviewHostGrid.IsVisible = true;
        SyncAutomationPreviewSwitcherButtonsOnUi();
    }

    internal void ShowRawFilePreviewSurfaceOnUi()
    {
        if (DocPreviewHostGrid is not null)
            DocPreviewHostGrid.IsVisible = false;
        if (AutomationPreviewHostGrid is not null)
            AutomationPreviewHostGrid.IsVisible = false;
        if (RawFilePreviewHostGrid is not null)
            RawFilePreviewHostGrid.IsVisible = true;
        if (RawPreviewBackToDocButton is not null)
            RawPreviewBackToDocButton.IsVisible = _docPreviewModel is not null;
    }

    private Button? ResolveDocumentPreviewDrawerToggleButton(PreviewActiveDrawer drawer) => drawer switch
    {
        PreviewActiveDrawer.Edit => DocPreviewEditToggleButton,
        PreviewActiveDrawer.Comment => DocPreviewCommentToggleButton,
        PreviewActiveDrawer.Compare => DocPreviewCompareToggleButton,
        PreviewActiveDrawer.AskAi => DocPreviewAskAiToggleButton,
        _ => null
    };

    private Control? ResolveDocumentPreviewDrawerContainer(PreviewActiveDrawer drawer) => drawer switch
    {
        PreviewActiveDrawer.Edit => DocPreviewEditDrawer,
        PreviewActiveDrawer.Comment => DocPreviewAnnotationsPanel,
        PreviewActiveDrawer.Compare => DocPreviewComparePanel,
        PreviewActiveDrawer.AskAi => DocPreviewAskModelBar,
        _ => null
    };

    internal void SetDocumentPreviewDrawerInUi(PreviewActiveDrawer drawer, bool forceRestoreToggleFocus = false)
    {
        var previousDrawer = _docPreviewActiveDrawer;
        var closingContainer = ResolveDocumentPreviewDrawerContainer(previousDrawer);
        var restoreToggle = ResolveDocumentPreviewDrawerToggleButton(previousDrawer);
        bool focusWasInsideClosing =
            drawer != previousDrawer &&
            closingContainer is { IsVisible: true } &&
            IsFocusInsideControl(closingContainer);

        _docPreviewActiveDrawer = drawer;
        SyncDocumentPreviewDrawersOnUi();

        if (drawer == PreviewActiveDrawer.None && previousDrawer != PreviewActiveDrawer.None)
        {
            var currentFocused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
            if (forceRestoreToggleFocus || focusWasInsideClosing || currentFocused is null or Window)
            {
                if (restoreToggle is { IsVisible: true, IsEnabled: true, Focusable: true })
                {
                    restoreToggle.Focus();
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!_closing && restoreToggle is { IsVisible: true, IsEnabled: true, Focusable: true })
                            restoreToggle.Focus();
                    }, DispatcherPriority.Input);
                }
                else if (Composer is { IsVisible: true, IsEnabled: true })
                {
                    Composer.Focus();
                }
            }
        }
    }

    internal void SetDocumentPreviewFitModeInUi(PreviewZoomMode mode)
    {
        _docPreviewZoomMode = mode;
        RecomputeAndApplyPdfZoomOnUi();
    }

    internal void SetDocumentPreviewZoomInUi(double zoomFactor)
    {
        _docPreviewZoomMode = PreviewZoomMode.ExplicitZoom;
        _docPreviewExplicitZoom = Math.Clamp(double.IsFinite(zoomFactor) ? zoomFactor : 1.0, 0.5, 3.0);
        RecomputeAndApplyPdfZoomOnUi();
    }

    internal void ApplyPreviewModelForSelfCheck(
        ArtifactPreviewModel model,
        IReadOnlyList<byte[]>? pagePngs = null,
        byte[]? rawBytes = null,
        string provenance = "Self-check")
    {
        ArgumentNullException.ThrowIfNull(model);
        _docPreviewArtifact = null;
        _docPreviewRevisions = [];
        _docPreviewActiveRevision = 1;
        _docPreviewSource = null;
        _docPreviewCloudCitation = null;
        _docPreviewCurrentBytes = rawBytes ?? [0x25, 0x50, 0x44, 0x46];
        _docPreviewModel = model;
        _docPreviewPagePngs = pagePngs ?? [];
        _docPreviewAnnotations = [];
        ApplyDocumentPreviewModelToUi(provenance, resetElementPosition: true);
    }

    internal static bool IsDocumentPreviewEligibleFileName(string? pathOrName)
    {
        if (string.IsNullOrWhiteSpace(pathOrName))
            return false;

        string ext = Path.GetExtension(pathOrName.Trim());
        if (string.IsNullOrEmpty(ext))
            return false;

        if (ExtraPreviewEligibleExtensions.Contains(ext))
            return true;

        return ChatAttachmentValidator.IsKnownTextExtension(pathOrName);
    }

    private void InitializeDocumentPreviewSubsystem()
    {
        if (DocPreviewAnchorKindPicker is not null)
        {
            _updatingDocPreviewPickers = true;
            try
            {
                DocPreviewAnchorKindPicker.Items.Clear();
                DocPreviewAnchorKindPicker.Items.Add(PickerItem("Paragraph", ArtifactAnchorKind.Paragraph));
                DocPreviewAnchorKindPicker.Items.Add(PickerItem("Cell", ArtifactAnchorKind.Cell));
                DocPreviewAnchorKindPicker.Items.Add(PickerItem("Slide", ArtifactAnchorKind.Slide));
                DocPreviewAnchorKindPicker.Items.Add(PickerItem("Page", ArtifactAnchorKind.Page));
                DocPreviewAnchorKindPicker.Items.Add(PickerItem("Line range", ArtifactAnchorKind.LineRange));
                DocPreviewAnchorKindPicker.SelectedIndex = 0;
            }
            finally
            {
                _updatingDocPreviewPickers = false;
            }
        }

        if (DocPreviewPdfScrollViewer is not null)
        {
            DocPreviewPdfScrollViewer.SizeChanged += (_, _) => RecomputeAndApplyPdfZoomOnUi();
        }

        if (WorkspaceInspectorPane is not null)
        {
            WorkspaceInspectorPane.PropertyChanged += (_, args) =>
            {
                if (args.Property == Layoutable.WidthProperty || args.Property == Visual.BoundsProperty)
                    RecomputeAndApplyPdfZoomOnUi();
            };
        }

        if (DocPreviewPdfVectorCanvas is not null)
        {
            DocPreviewPdfVectorCanvas.AnnotationClicked = ann =>
            {
                SelectDocumentPreviewAnchor(
                    ArtifactAnchorKind.Page,
                    ann.PageNumber.ToString(CultureInfo.InvariantCulture),
                    ann.Contents);
                SetDocumentPreviewDrawerInUi(PreviewActiveDrawer.Comment);
            };
        }

        SyncDocumentPreviewDrawersOnUi();
    }

    internal DocumentWorkerClient? EnsureDocumentWorkerClient()
    {
        if (_closing || _workspaceStore is null)
            return null;

        _documentWorker ??= new DocumentWorkerClient();
        return _documentWorker;
    }

    internal ChatArtifactCoordinator? EnsureChatArtifactCoordinator()
    {
        if (_closing || _workspaceStore is null || _store is null)
            return null;

        var worker = EnsureDocumentWorkerClient();
        if (worker is null)
            return null;

        var connRuntime = HasEnabledProjectConnectorsOrMcp(_activeProject?.Id)
            ? EnsureConnectorRuntime()
            : _connectorRuntime;

        if (_chatArtifactCoordinator is not null &&
            ReferenceEquals(_chatArtifactCoordinator.Worker, worker) &&
            ReferenceEquals(_chatArtifactCoordinator.ConnectorRuntime, connRuntime) &&
            ReferenceEquals(_chatArtifactCoordinator.AutomationRuntime, _m8AutomationRuntime))
        {
            return _chatArtifactCoordinator;
        }

        if (_chatArtifactCoordinator is { } prior)
        {
            _chatArtifactCoordinator = null;
            try { prior.Dispose(); } catch { }
        }

        _chatArtifactCoordinator = new ChatArtifactCoordinator(
            workspaceStore: _workspaceStore,
            chatStore: _store,
            worker: worker,
            httpClient: _http,
            readApiKey: id => _credentialStore.ReadKey(id),
            connectorRuntime: connRuntime,
            automationRuntime: _m8AutomationRuntime,
            ownsAutomationRuntime: false);

        return _chatArtifactCoordinator;
    }

    private async Task DisposeDocumentPreviewSubsystemAsync()
    {
        if (_chatArtifactCoordinator is { } coord)
        {
            _chatArtifactCoordinator = null;
            try
            {
                await coord.DisposeAsync();
            }
            catch (Exception)
            {
            }
        }

        if (_documentWorker is { } worker)
        {
            _documentWorker = null;
            try
            {
                await worker.DisposeAsync();
            }
            catch (Exception)
            {
            }
        }

        try
        {
            await DocumentIngestionService.Shared.Worker.ShutdownAsync();
        }
        catch (Exception)
        {
        }
    }

    internal void ClearDocumentPreviewPane()
    {
        _docPreviewArtifact = null;
        _docPreviewRevisions = [];
        _docPreviewActiveRevision = 1;
        _docPreviewSource = null;
        _docPreviewCloudCitation = null;
        _docPreviewCurrentBytes = [];
        _docPreviewModel = null;
        _docPreviewPagePngs = [];
        _docPreviewAnnotations = [];
        _docPreviewSelectedAnchorRef = null;
        _docPreviewSelectedText = null;
        _docPreviewLoadedPptxSlideNumber = 0;
        _docPreviewLoadedPptxTitle = null;
        _docPreviewLoadedPptxBodyText = null;
        _docPreviewLoadedPptxNotes = null;

        DisposeDocPreviewPdfBitmap();
        DisposeDocPreviewPptxBitmaps();
        _docPreviewActiveDrawer = PreviewActiveDrawer.None;

        if (DocPreviewPdfVectorCanvas is not null)
        {
            DocPreviewPdfVectorCanvas.Page = null;
            DocPreviewPdfVectorCanvas.IsVisible = false;
        }
        if (DocPreviewPdfPageImage is not null)
            DocPreviewPdfPageImage.IsVisible = false;

        if (DocPreviewTitleLabel is not null)
            DocPreviewTitleLabel.Text = "No document open";
        if (DocPreviewFormatBadgeLabel is not null)
            DocPreviewFormatBadgeLabel.Text = "—";
        if (DocPreviewProvenanceLabel is not null)
            DocPreviewProvenanceLabel.Text = "No source selected";
        if (DocPreviewEmptyBanner is not null)
            DocPreviewEmptyBanner.IsVisible = true;
        if (DocPreviewUnsupportedBanner is not null)
            DocPreviewUnsupportedBanner.IsVisible = false;
        if (DocPreviewDocxPanel is not null)
            DocPreviewDocxPanel.IsVisible = false;
        if (DocPreviewXlsxPanel is not null)
            DocPreviewXlsxPanel.IsVisible = false;
        if (DocPreviewPptxPanel is not null)
            DocPreviewPptxPanel.IsVisible = false;
        if (DocPreviewPdfPanel is not null)
            DocPreviewPdfPanel.IsVisible = false;
        if (DocPreviewTextPanel is not null)
            DocPreviewTextPanel.IsVisible = false;
        if (DocPreviewWriteBackButton is not null)
            DocPreviewWriteBackButton.IsVisible = false;
        if (AutomationPreviewHostGrid is not null)
            AutomationPreviewHostGrid.IsVisible = false;

        SyncAutomationPreviewSwitcherButtonsOnUi();
        SyncDocumentPreviewDrawersOnUi();
    }

    private void DisposeDocPreviewPdfBitmap()
    {
        if (DocPreviewPdfPageImage is not null)
            DocPreviewPdfPageImage.Source = null;

        if (_docPreviewPdfBitmap is { } oldBmp)
        {
            _docPreviewPdfBitmap = null;
            oldBmp.Dispose();
        }
    }

    private void DisposeDocPreviewPptxBitmaps()
    {
        DocPreviewPptxCanvas?.Children.Clear();
        if (_docPreviewPptxBitmaps.Count == 0)
            return;

        foreach (var bmp in _docPreviewPptxBitmaps)
        {
            try { bmp.Dispose(); } catch { }
        }
        _docPreviewPptxBitmaps.Clear();
    }

    private void RefreshDocumentPreviewControls(bool available, bool threadAvailable, bool streaming)
    {
        bool hasDoc = _docPreviewModel is not null && _docPreviewCurrentBytes.Length > 0;
        bool hasMultiRevisions = _docPreviewRevisions.Count >= 2;
        bool isPdf = hasDoc && _docPreviewModel?.Format == ArtifactFormat.Pdf;

        if (DocPreviewArtifactPicker is not null)
            DocPreviewArtifactPicker.IsEnabled = available;
        if (DocPreviewRevisionPicker is not null)
            DocPreviewRevisionPicker.IsEnabled = available && _docPreviewRevisions.Count > 0;
        if (DocPreviewEditToggleButton is not null)
            DocPreviewEditToggleButton.IsEnabled = available && hasDoc;
        if (DocPreviewCommentToggleButton is not null)
            DocPreviewCommentToggleButton.IsEnabled = available && hasDoc;
        if (DocPreviewCompareToggleButton is not null)
            DocPreviewCompareToggleButton.IsEnabled = available && hasMultiRevisions;
        if (DocPreviewAskAiToggleButton is not null)
            DocPreviewAskAiToggleButton.IsEnabled = threadAvailable && hasDoc;
        if (DocPreviewExportButton is not null)
            DocPreviewExportButton.IsEnabled = available && hasDoc;
        SyncDocPreviewCloudWriteBackButton(available, streaming, hasDoc);
        if (DocPreviewRunCompareButton is not null)
            DocPreviewRunCompareButton.IsEnabled = available && hasMultiRevisions;

        if (DocPreviewFitWidthButton is not null)
            DocPreviewFitWidthButton.IsEnabled = isPdf;
        if (DocPreviewFitPageButton is not null)
            DocPreviewFitPageButton.IsEnabled = isPdf;
        if (DocPreviewZoomOutButton is not null)
            DocPreviewZoomOutButton.IsEnabled = isPdf;
        if (DocPreviewZoomInButton is not null)
            DocPreviewZoomInButton.IsEnabled = isPdf;
        if (DocPreviewPdfTextToggleButton is not null)
            DocPreviewPdfTextToggleButton.IsEnabled = isPdf;

        if (DocPreviewDocxSaveEditButton is not null)
            DocPreviewDocxSaveEditButton.IsEnabled = available && !streaming && hasDoc;
        if (DocPreviewXlsxApplyCellButton is not null)
            DocPreviewXlsxApplyCellButton.IsEnabled = available && !streaming && hasDoc;
        if (DocPreviewPptxSaveSlideButton is not null)
            DocPreviewPptxSaveSlideButton.IsEnabled = available && !streaming && hasDoc;
        if (DocPreviewPdfApplyEditButton is not null)
            DocPreviewPdfApplyEditButton.IsEnabled = available && !streaming && hasDoc;
        if (DocPreviewTextSaveButton is not null)
            DocPreviewTextSaveButton.IsEnabled = available && !streaming && hasDoc;

        if (DocPreviewAddAnnotationButton is not null)
            DocPreviewAddAnnotationButton.IsEnabled = available && !streaming && hasDoc;
        if (DocPreviewAskModelSendButton is not null)
            DocPreviewAskModelSendButton.IsEnabled = threadAvailable && !streaming && hasDoc;
    }

    internal async Task RefreshDocumentPreviewArtifactPickerAsync()
    {
        if (_workspaceStore is null || _closing || DocPreviewArtifactPicker is null)
            return;

        string? projId = _activeProject?.Id;
        string? threadId = _thread?.Id;
        var artifacts = await InStorageAsync(() =>
        {
            var merged = new List<ArtifactRecord>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(projId))
            {
                foreach (var a in _workspaceStore.ListArtifacts(projectId: projId))
                {
                    if (seen.Add(a.Id))
                        merged.Add(a);
                }
            }
            if (!string.IsNullOrWhiteSpace(threadId))
            {
                foreach (var a in _workspaceStore.ListArtifacts(threadId: threadId))
                {
                    if (seen.Add(a.Id))
                        merged.Add(a);
                }
            }
            if (merged.Count == 0 && string.IsNullOrWhiteSpace(projId))
            {
                foreach (var a in _workspaceStore.ListArtifacts())
                {
                    if (seen.Add(a.Id))
                        merged.Add(a);
                }
            }
            return (IReadOnlyList<ArtifactRecord>)merged;
        });

        if (_closing || DocPreviewArtifactPicker is null)
            return;

        _updatingDocPreviewPickers = true;
        try
        {
            string? selectedId = _docPreviewArtifact?.Id;
            DocPreviewArtifactPicker.Items.Clear();
            ComboBoxItem? match = null;
            foreach (var art in artifacts)
            {
                string badge = ArtifactFormatters.FormatBadgeLabel(art.Format);
                var item = PickerItem($"{art.Title} ({badge} · v{art.CurrentRevisionNumber})", art.Id);
                DocPreviewArtifactPicker.Items.Add(item);
                if (selectedId is not null && string.Equals(art.Id, selectedId, StringComparison.Ordinal))
                    match = item;
            }
            DocPreviewArtifactPicker.SelectedItem = match;
        }
        finally
        {
            _updatingDocPreviewPickers = false;
        }
    }

    // ==================== Entry Points into Document Preview ====================

    internal Task OpenArtifactCardInDocumentPreviewAsync(ConversationArtifactCard card)
    {
        ArgumentNullException.ThrowIfNull(card);
        return OpenArtifactInDocumentPreviewAsync(card.ArtifactId, card.RevisionNumber);
    }

    internal Task QueueOpenArtifactCardInPreviewAsync(ConversationArtifactCard card)
    {
        StartAction(() => OpenArtifactCardInDocumentPreviewAsync(card));
        return Task.CompletedTask;
    }

    internal Task QueueOpenAttachmentInPreviewAsync(ChatAttachment attachment)
    {
        StartAction(() => OpenAttachmentInDocumentPreviewAsync(attachment));
        return Task.CompletedTask;
    }

    internal async Task OpenArtifactInDocumentPreviewAsync(string artifactId, int? revisionNumber = null)
    {
        var worker = EnsureDocumentWorkerClient();
        if (_workspaceStore is null || worker is null)
            throw new WorkspaceValidationException("invalid_state", "Document Preview is not initialized.");

        var loaded = await InStorageAsync(() =>
        {
            var art = _workspaceStore.RequireArtifact(artifactId);
            var revs = _workspaceStore.ListArtifactRevisions(art.Id);
            int revNum = revisionNumber ?? art.CurrentRevisionNumber;
            var activeRev = _workspaceStore.RequireArtifactRevision(art.Id, revNum);
            byte[] bytes = _workspaceStore.ReadArtifactRevisionBytes(art.Id, revNum);
            var anns = _workspaceStore.ListArtifactAnnotations(art.Id);
            var cachedPngPaths = _workspaceStore.GetArtifactPagePreviewPaths(activeRev.Sha256);
            string? sourceAssetLabel = !string.IsNullOrWhiteSpace(art.SourceAssetId)
                ? _workspaceStore.GetAsset(art.SourceAssetId!)?.DisplayLabel
                : null;
            return (art, revs, activeRev, bytes, anns, cachedPngPaths, sourceAssetLabel);
        });

        var (preview, workerPngs) = await worker.RenderPreviewAsync(
            loaded.art.FileName,
            loaded.art.Format,
            loaded.art.MediaType,
            loaded.bytes);

        IReadOnlyList<byte[]> effectivePngs = workerPngs;
        if (effectivePngs.Count == 0 && loaded.cachedPngPaths.Count > 0)
        {
            var diskPngs = new List<byte[]>(loaded.cachedPngPaths.Count);
            foreach (string p in loaded.cachedPngPaths)
            {
                if (File.Exists(p))
                    diskPngs.Add(await File.ReadAllBytesAsync(p));
            }
            effectivePngs = diskPngs;
        }

        _docPreviewSource = null;
        _docPreviewArtifact = loaded.art;
        _docPreviewRevisions = loaded.revs;
        _docPreviewActiveRevision = loaded.activeRev.RevisionNumber;
        _docPreviewCurrentBytes = loaded.bytes;
        _docPreviewModel = preview;
        _docPreviewPagePngs = effectivePngs;
        _docPreviewAnnotations = loaded.anns;
        _docPreviewCloudCitation = await InStorageAsync(() => ResolveCloudCitationForPreviewArtifact(loaded.art));

        string provenance = _docPreviewCloudCitation is { } cloudCite
            ? $"Artifact · v{loaded.activeRev.RevisionNumber} ({cloudCite.ProviderLabel})"
            : !string.IsNullOrWhiteSpace(loaded.sourceAssetLabel)
                ? $"Artifact · v{loaded.activeRev.RevisionNumber} ({loaded.sourceAssetLabel})"
                : (!string.IsNullOrWhiteSpace(loaded.art.SourcePath)
                    ? $"Artifact · v{loaded.activeRev.RevisionNumber} (Project file)"
                    : $"Artifact · v{loaded.activeRev.RevisionNumber}");

        await OpenWorkDockTabAsync("preview");
        await RefreshDocumentPreviewArtifactPickerAsync();
        ApplyDocumentPreviewModelToUi(provenance, resetElementPosition: true);
        RecordDiagnostic("doc_preview", "opened");
    }

    internal async Task OpenAttachmentInDocumentPreviewAsync(ChatAttachment attachment)
    {
        ArgumentNullException.ThrowIfNull(attachment);
        if (EnsureDocumentWorkerClient() is null)
            throw new WorkspaceValidationException("invalid_state", "Document Preview is not initialized.");

        byte[] bytes = await attachment.ReadBytesAsync();
        if (bytes.Length == 0)
            throw new WorkspaceValidationException("empty_file", "Attachment is empty.");
        if (bytes.Length > ChatAttachmentValidator.MaxDocumentBytes)
            throw new WorkspaceValidationException("file_too_large", "Attachment exceeds 20 MiB Document Preview limit.");

        await OpenUnimportedSourceInDocumentPreviewAsync(new EphemeralPreviewSource(
            ProvenanceBadge: "Turn attachment",
            Title: Path.GetFileNameWithoutExtension(attachment.FileName),
            FileName: attachment.FileName,
            MediaType: attachment.MediaType,
            Bytes: bytes,
            SourceAssetId: null,
            SourcePath: null));
    }

    internal async Task OpenWorkspaceFileInDocumentPreviewAsync(string rootPath, string relativePath)
    {
        if (EnsureDocumentWorkerClient() is null)
            throw new WorkspaceValidationException("invalid_state", "Document Preview is not initialized.");

        string fullPath = ScopedFileExplorer.ResolveScopedPath(rootPath, relativePath, allowRootItself: false);
        var info = new FileInfo(fullPath);
        if (!info.Exists)
            throw new WorkspaceNotFoundException("file_not_found", "Selected workspace file does not exist.");
        if (info.Length > ChatAttachmentValidator.MaxDocumentBytes)
            throw new WorkspaceValidationException("file_too_large", "Workspace file exceeds 20 MiB Document Preview limit.");

        byte[] bytes = await File.ReadAllBytesAsync(fullPath);
        string fileName = Path.GetFileName(fullPath);
        string mediaType = GuessPreviewMediaType(fileName, bytes);

        await OpenUnimportedSourceInDocumentPreviewAsync(new EphemeralPreviewSource(
            ProvenanceBadge: "Project file",
            Title: Path.GetFileNameWithoutExtension(fileName),
            FileName: fileName,
            MediaType: mediaType,
            Bytes: bytes,
            SourceAssetId: null,
            SourcePath: fullPath));
    }

    internal async Task OpenAssetInDocumentPreviewAsync(WorkspaceAsset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        if (EnsureDocumentWorkerClient() is null)
            throw new WorkspaceValidationException("invalid_state", "Document Preview is not initialized.");

        if (string.IsNullOrWhiteSpace(asset.ResolvedPath) || !File.Exists(asset.ResolvedPath))
            throw new WorkspaceNotFoundException("asset_missing", "Asset file is missing on disk.");

        var info = new FileInfo(asset.ResolvedPath);
        if (info.Length > ChatAttachmentValidator.MaxDocumentBytes)
            throw new WorkspaceValidationException("file_too_large", "Asset exceeds 20 MiB Document Preview limit.");

        byte[] bytes = await File.ReadAllBytesAsync(asset.ResolvedPath);
        string? sourcePath = asset.LinkKind == AssetLinkKind.LibraryReference ? null : asset.ResolvedPath;

        await OpenUnimportedSourceInDocumentPreviewAsync(new EphemeralPreviewSource(
            ProvenanceBadge: asset.DisplayLabel,
            Title: Path.GetFileNameWithoutExtension(asset.FileName),
            FileName: asset.FileName,
            MediaType: asset.MediaType,
            Bytes: bytes,
            SourceAssetId: asset.Id,
            SourcePath: sourcePath));
    }

    internal async Task OpenLibraryItemInDocumentPreviewAsync(string libraryItemId)
    {
        if (_workspaceStore is null || EnsureDocumentWorkerClient() is null)
            throw new WorkspaceValidationException("invalid_state", "Document Preview is not initialized.");

        var item = await InStorageAsync(() =>
            _workspaceStore.ListLibraryItems().FirstOrDefault(li => string.Equals(li.Id, libraryItemId, StringComparison.Ordinal)))
            ?? throw new WorkspaceNotFoundException("library_item_not_found", $"Shared library item '{libraryItemId}' was not found.");

        string blobPath = Path.IsPathRooted(item.BlobPath)
            ? item.BlobPath
            : Path.Combine(_profileDirectory, item.BlobPath.Replace('/', Path.DirectorySeparatorChar));
        var info = new FileInfo(blobPath);
        if (!info.Exists)
            throw new WorkspaceNotFoundException("library_blob_missing", "Shared library file is missing on disk.");
        if (info.Length > ChatAttachmentValidator.MaxDocumentBytes)
            throw new WorkspaceValidationException("file_too_large", "Shared library file exceeds 20 MiB Document Preview limit.");

        byte[] bytes = await File.ReadAllBytesAsync(blobPath);
        string? matchedAssetId = _activeProjectAssets
            .FirstOrDefault(a => string.Equals(a.LibraryItemId, item.Id, StringComparison.Ordinal))?.Id;

        await OpenUnimportedSourceInDocumentPreviewAsync(new EphemeralPreviewSource(
            ProvenanceBadge: "Shared library",
            Title: Path.GetFileNameWithoutExtension(item.FileName),
            FileName: item.FileName,
            MediaType: item.MediaType,
            Bytes: bytes,
            SourceAssetId: matchedAssetId,
            SourcePath: null));
    }

    private async Task OpenUnimportedSourceInDocumentPreviewAsync(
        EphemeralPreviewSource source,
        bool preserveCloudCitation = false)
    {
        var worker = EnsureDocumentWorkerClient()
            ?? throw new WorkspaceValidationException("invalid_state", "Document Preview is not initialized.");

        ArtifactFormat? detectedFormat = ArtifactFormatters.TryDetectArtifactFormat(
            source.FileName,
            source.MediaType,
            source.Bytes,
            out var fmt)
            ? fmt
            : null;

        var (preview, pngs) = await worker.RenderPreviewAsync(
            source.FileName,
            detectedFormat,
            source.MediaType,
            source.Bytes);

        _docPreviewArtifact = null;
        _docPreviewRevisions = [];
        _docPreviewActiveRevision = 1;
        _docPreviewSource = source;
        if (!preserveCloudCitation)
        {
            _docPreviewCloudCitation = source.Citation is { SourceKind: ExternalCitationSourceKind.CloudConnector } cc
                ? cc
                : null;
        }
        _docPreviewCurrentBytes = source.Bytes;
        _docPreviewModel = preview;
        _docPreviewPagePngs = pngs;
        _docPreviewAnnotations = [];

        await OpenWorkDockTabAsync("preview");
        await RefreshDocumentPreviewArtifactPickerAsync();
        ApplyDocumentPreviewModelToUi(source.ProvenanceBadge, resetElementPosition: true);
        RecordDiagnostic("doc_preview", "opened");
    }

    private static string GuessPreviewMediaType(string fileName, ReadOnlySpan<byte> bytes)
    {
        if (ArtifactFormatters.TryDetectArtifactFormat(fileName, null, bytes, out var fmt))
            return ArtifactFormatters.GetCanonicalMediaType(fmt, fileName);
        return "text/plain";
    }

    private async Task<(ArtifactRecord Artifact, ArtifactRevisionRecord Revision)> EnsureCurrentPreviewArtifactAsync()
    {
        if (_workspaceStore is null)
            throw new WorkspaceValidationException("invalid_state", "Workspace store is not initialized.");

        if (_docPreviewArtifact is { } existingArt)
        {
            var rev = await InStorageAsync(() => _workspaceStore.RequireArtifactRevision(existingArt.Id, _docPreviewActiveRevision));
            return (existingArt, rev);
        }

        if (_docPreviewSource is not { } src)
            throw new WorkspaceValidationException("no_document_open", "Open a document in Document Preview first.");

        string? projId = _activeProject?.Id;
        string? threadId = _thread?.Id;
        var imported = await InStorageAsync(() => _workspaceStore.EnsureArtifactFromSource(
            projectId: projId,
            threadId: threadId,
            fileName: src.FileName,
            mediaType: src.MediaType,
            sourceBytes: src.Bytes,
            sourceAssetId: src.SourceAssetId,
            sourcePath: src.SourcePath,
            title: src.Title));

        var allRevs = await InStorageAsync(() => _workspaceStore.ListArtifactRevisions(imported.Artifact.Id));
        if (src.Citation is { SourceKind: ExternalCitationSourceKind.CloudConnector } cloudCite)
        {
            _artifactCloudCitationMap[imported.Artifact.Id] = cloudCite.Id;
            _docPreviewCloudCitation = cloudCite;
        }
        _docPreviewArtifact = imported.Artifact;
        _docPreviewRevisions = allRevs;
        _docPreviewActiveRevision = imported.Revision.RevisionNumber;
        _docPreviewSource = null;
        await RefreshDocumentPreviewArtifactPickerAsync();
        return imported;
    }

    // ==================== UI Rendering for Format Panels ====================

    private void ApplyDocumentPreviewModelToUi(string provenanceBadge, bool resetElementPosition)
    {
        if (_docPreviewModel is not { } model)
        {
            ClearDocumentPreviewPane();
            return;
        }

        ShowDocumentPreviewSurfaceOnUi();
        if (resetElementPosition)
        {
            _docPreviewActiveDrawer = PreviewActiveDrawer.None;
            _docPreviewZoomMode = PreviewZoomMode.FitWidth;
            _docPreviewExplicitZoom = 1.0;
            _docPreviewShowExtractedPdfText = false;
        }
        else if (_docPreviewActiveDrawer == PreviewActiveDrawer.Compare && _docPreviewRevisions.Count < 2)
        {
            _docPreviewActiveDrawer = PreviewActiveDrawer.None;
        }

        if (DocPreviewEmptyBanner is not null)
            DocPreviewEmptyBanner.IsVisible = false;

        if (DocPreviewTitleLabel is not null)
            DocPreviewTitleLabel.Text = string.IsNullOrWhiteSpace(model.Title) ? model.FileName : model.Title;
        if (DocPreviewFormatBadgeLabel is not null)
            DocPreviewFormatBadgeLabel.Text = ArtifactFormatters.FormatBadgeLabel(model.Format);
        if (DocPreviewProvenanceLabel is not null)
            DocPreviewProvenanceLabel.Text = provenanceBadge;

        PopulateRevisionPickers();

        // Hide unsupported banner unless PDF explicitly reports direct text edit unsupported
        if (DocPreviewUnsupportedBanner is not null && DocPreviewUnsupportedLabel is not null)
        {
            if (model.Format == ArtifactFormat.Pdf && model.Pdf is { SupportsDirectTextEdit: false } pdfInfo &&
                !string.IsNullOrWhiteSpace(pdfInfo.UnsupportedEditReason))
            {
                DocPreviewUnsupportedLabel.Text = pdfInfo.UnsupportedEditReason;
                DocPreviewUnsupportedBanner.IsVisible = true;
            }
            else
            {
                DocPreviewUnsupportedBanner.IsVisible = false;
                DocPreviewUnsupportedLabel.Text = "";
            }
        }

        if (DocPreviewDocxPanel is not null)
            DocPreviewDocxPanel.IsVisible = model.Format == ArtifactFormat.Docx;
        if (DocPreviewXlsxPanel is not null)
            DocPreviewXlsxPanel.IsVisible = model.Format == ArtifactFormat.Xlsx;
        if (DocPreviewPptxPanel is not null)
            DocPreviewPptxPanel.IsVisible = model.Format == ArtifactFormat.Pptx;
        if (DocPreviewPdfPanel is not null)
            DocPreviewPdfPanel.IsVisible = model.Format == ArtifactFormat.Pdf;

        bool isTextFamily = model.Format is ArtifactFormat.Markdown or ArtifactFormat.Csv or ArtifactFormat.StructuredText or ArtifactFormat.PlainText;
        if (DocPreviewTextPanel is not null)
            DocPreviewTextPanel.IsVisible = isTextFamily;

        if (DocPreviewDocxEditSection is not null)
            DocPreviewDocxEditSection.IsVisible = model.Format == ArtifactFormat.Docx;
        if (DocPreviewXlsxEditSection is not null)
            DocPreviewXlsxEditSection.IsVisible = model.Format == ArtifactFormat.Xlsx;
        if (DocPreviewPptxEditSection is not null)
            DocPreviewPptxEditSection.IsVisible = model.Format == ArtifactFormat.Pptx;
        if (DocPreviewPdfEditSection is not null)
            DocPreviewPdfEditSection.IsVisible = model.Format == ArtifactFormat.Pdf;
        if (DocPreviewTextEditSection is not null)
            DocPreviewTextEditSection.IsVisible = isTextFamily;

        switch (model.Format)
        {
            case ArtifactFormat.Docx:
                DisposeDocPreviewPdfBitmap();
                DisposeDocPreviewPptxBitmaps();
                if (DocPreviewPdfVectorCanvas is not null)
                {
                    DocPreviewPdfVectorCanvas.Page = null;
                    DocPreviewPdfVectorCanvas.IsVisible = false;
                }
                RenderDocxPreviewPanel(model, resetElementPosition);
                break;

            case ArtifactFormat.Xlsx:
                DisposeDocPreviewPdfBitmap();
                DisposeDocPreviewPptxBitmaps();
                if (DocPreviewPdfVectorCanvas is not null)
                {
                    DocPreviewPdfVectorCanvas.Page = null;
                    DocPreviewPdfVectorCanvas.IsVisible = false;
                }
                RenderXlsxPreviewPanel(model, resetElementPosition);
                break;

            case ArtifactFormat.Pptx:
                DisposeDocPreviewPdfBitmap();
                if (DocPreviewPdfVectorCanvas is not null)
                {
                    DocPreviewPdfVectorCanvas.Page = null;
                    DocPreviewPdfVectorCanvas.IsVisible = false;
                }
                RenderPptxPreviewPanel(model, resetElementPosition);
                break;

            case ArtifactFormat.Pdf:
                DisposeDocPreviewPptxBitmaps();
                RenderPdfPreviewPanel(model, resetElementPosition);
                break;

            default:
                DisposeDocPreviewPdfBitmap();
                DisposeDocPreviewPptxBitmaps();
                if (DocPreviewPdfVectorCanvas is not null)
                {
                    DocPreviewPdfVectorCanvas.Page = null;
                    DocPreviewPdfVectorCanvas.IsVisible = false;
                }
                RenderTextFamilyPreviewPanel(model, resetElementPosition);
                break;
        }

        RenderDocumentPreviewAnnotationsList();
        SyncDocumentPreviewDrawersOnUi();
        RefreshControls();
    }

    private void SyncDocumentPreviewDrawersOnUi()
    {
        bool hasDoc = _docPreviewModel is not null;
        var active = hasDoc ? _docPreviewActiveDrawer : PreviewActiveDrawer.None;

        if (DocPreviewEditDrawer is not null)
            DocPreviewEditDrawer.IsVisible = active == PreviewActiveDrawer.Edit;
        if (DocPreviewAnnotationsPanel is not null)
            DocPreviewAnnotationsPanel.IsVisible = active == PreviewActiveDrawer.Comment;
        if (DocPreviewComparePanel is not null)
            DocPreviewComparePanel.IsVisible = active == PreviewActiveDrawer.Compare;
        if (DocPreviewAskModelBar is not null)
            DocPreviewAskModelBar.IsVisible = active == PreviewActiveDrawer.AskAi;

        StylePreviewDrawerToggle(DocPreviewEditToggleButton, "Edit", active == PreviewActiveDrawer.Edit);
        StylePreviewDrawerToggle(DocPreviewCommentToggleButton, "Comment", active == PreviewActiveDrawer.Comment);
        StylePreviewDrawerToggle(DocPreviewCompareToggleButton, "Compare", active == PreviewActiveDrawer.Compare);
        StylePreviewDrawerToggle(DocPreviewAskAiToggleButton, "Ask AI", active == PreviewActiveDrawer.AskAi);

        if (active == PreviewActiveDrawer.Edit &&
            _docPreviewModel is { Format: ArtifactFormat.Markdown or ArtifactFormat.Csv or ArtifactFormat.StructuredText or ArtifactFormat.PlainText })
        {
            SetDocumentPreviewTextMode(sourceMode: true);
        }
    }

    private static void StylePreviewDrawerToggle(Button? btn, string label, bool active)
    {
        if (btn is null)
            return;

        btn.Content = active ? $"● {label}" : label;
        btn.FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal;
        btn.Background = active ? Palette("Blossom") : Brushes.Transparent;
    }

    private void PopulateRevisionPickers()
    {
        _updatingDocPreviewPickers = true;
        try
        {
            if (DocPreviewRevisionPicker is not null)
            {
                DocPreviewRevisionPicker.Items.Clear();
                if (_docPreviewRevisions.Count == 0)
                {
                    var unimported = PickerItem("Source baseline (unmodified)", 1);
                    DocPreviewRevisionPicker.Items.Add(unimported);
                    DocPreviewRevisionPicker.SelectedItem = unimported;
                }
                else
                {
                    ComboBoxItem? activeItem = null;
                    foreach (var rev in _docPreviewRevisions)
                    {
                        string author = ArtifactFormatters.FormatAuthorKind(rev.AuthorKind);
                        string label = string.IsNullOrWhiteSpace(rev.ChangeSummary)
                            ? $"v{rev.RevisionNumber} · {author}"
                            : $"v{rev.RevisionNumber} · {author} — {rev.ChangeSummary}";
                        var item = PickerItem(label, rev.RevisionNumber);
                        DocPreviewRevisionPicker.Items.Add(item);
                        if (rev.RevisionNumber == _docPreviewActiveRevision)
                            activeItem = item;
                    }
                    DocPreviewRevisionPicker.SelectedItem = activeItem ?? DocPreviewRevisionPicker.Items[^1];
                }
            }

            if (DocPreviewCompareLeftPicker is not null && DocPreviewCompareRightPicker is not null)
            {
                DocPreviewCompareLeftPicker.Items.Clear();
                DocPreviewCompareRightPicker.Items.Clear();
                ComboBoxItem? leftSel = null;
                ComboBoxItem? rightSel = null;
                int defaultLeft = _docPreviewRevisions.Count >= 2 ? _docPreviewRevisions[^2].RevisionNumber : 1;
                int defaultRight = _docPreviewRevisions.Count >= 1 ? _docPreviewRevisions[^1].RevisionNumber : 1;

                foreach (var rev in _docPreviewRevisions)
                {
                    var li = PickerItem($"v{rev.RevisionNumber}", rev.RevisionNumber);
                    var ri = PickerItem($"v{rev.RevisionNumber}", rev.RevisionNumber);
                    DocPreviewCompareLeftPicker.Items.Add(li);
                    DocPreviewCompareRightPicker.Items.Add(ri);
                    if (rev.RevisionNumber == defaultLeft)
                        leftSel = li;
                    if (rev.RevisionNumber == defaultRight)
                        rightSel = ri;
                }

                DocPreviewCompareLeftPicker.SelectedItem = leftSel;
                DocPreviewCompareRightPicker.SelectedItem = rightSel;
            }
        }
        finally
        {
            _updatingDocPreviewPickers = false;
        }
    }

    // ---- 1. DOCX Panel ----

    private void RenderDocxPreviewPanel(ArtifactPreviewModel model, bool resetElementPosition)
    {
        if (DocPreviewDocxBlocksPanel is null || model.Docx is not { } docx)
            return;

        DocPreviewDocxBlocksPanel.Children.Clear();

        if (docx.TrackedInsertionsCount > 0 || docx.TrackedDeletionsCount > 0)
        {
            DocPreviewDocxBlocksPanel.Children.Add(new Border
            {
                Background = Palette("Blush"),
                BorderBrush = Palette("AccentRose"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(8, 4),
                Child = new TextBlock
                {
                    Text = $"Tracked changes: +{docx.TrackedInsertionsCount} insertion(s), −{docx.TrackedDeletionsCount} deletion(s)",
                    FontSize = 11,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = Palette("AccentRose")
                }
            });
        }

        foreach (var para in docx.Paragraphs)
        {
            bool isHeading = para.StyleId.Contains("Heading", StringComparison.OrdinalIgnoreCase) ||
                             para.StyleId.Contains("Title", StringComparison.OrdinalIgnoreCase);
            double fontSize = para.StyleId.Contains("1", StringComparison.Ordinal) || para.StyleId.Contains("Title", StringComparison.OrdinalIgnoreCase)
                ? 15
                : (isHeading ? 13.5 : 12);

            var runWrap = new WrapPanel { Orientation = Orientation.Horizontal };
            if (para.IsListItem)
            {
                runWrap.Children.Add(new TextBlock
                {
                    Text = new string(' ', Math.Clamp(para.ListLevel, 0, 4) * 2) + "• ",
                    FontSize = fontSize,
                    FontWeight = FontWeight.Bold
                });
            }

            if (para.Runs.Count > 0)
            {
                foreach (var run in para.Runs)
                {
                    var tb = new TextBlock
                    {
                        Text = run.Text,
                        FontSize = run.FontSizePt is > 0 ? Math.Clamp(run.FontSizePt.Value, 9, 20) : fontSize,
                        FontWeight = (isHeading || run.IsBold || run.IsInserted) ? FontWeight.SemiBold : FontWeight.Normal,
                        FontStyle = run.IsItalic ? FontStyle.Italic : FontStyle.Normal,
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 0, 2, 0)
                    };

                    var decorations = new TextDecorationCollection();
                    if (run.IsUnderline || run.IsInserted)
                        decorations.Add(new TextDecoration { Location = TextDecorationLocation.Underline });
                    if (run.IsDeleted)
                        decorations.Add(new TextDecoration { Location = TextDecorationLocation.Strikethrough });
                    if (decorations.Count > 0)
                        tb.TextDecorations = decorations;

                    if (run.IsDeleted)
                        tb.Foreground = Palette("AccentRose");
                    else if (run.IsInserted)
                        tb.Foreground = new SolidColorBrush(Color.Parse("#1F6F43"));

                    if (run.IsInserted || run.IsDeleted)
                    {
                        var highlight = new Border
                        {
                            CornerRadius = new CornerRadius(3),
                            Padding = new Thickness(3, 0),
                            Margin = new Thickness(0, 0, 2, 1),
                            Background = run.IsInserted
                                ? new SolidColorBrush(Color.Parse("#E3F6EC"))
                                : Palette("Blush"),
                            Child = tb
                        };
                        ToolTip.SetTip(highlight, $"{(run.IsInserted ? "Inserted" : "Deleted")} by {run.ChangeAuthor ?? "Author"}");
                        runWrap.Children.Add(highlight);
                    }
                    else
                    {
                        runWrap.Children.Add(tb);
                    }
                }
            }
            else
            {
                runWrap.Children.Add(new TextBlock
                {
                    Text = para.PlainText,
                    FontSize = fontSize,
                    FontWeight = isHeading ? FontWeight.SemiBold : FontWeight.Normal,
                    TextWrapping = TextWrapping.Wrap
                });
            }

            int capturedIdx = para.Index;
            string capturedAnchor = para.AnchorRef;
            string capturedText = para.PlainText;
            var blockBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(6, 4),
                Background = Brushes.Transparent,
                BorderBrush = para.HasTrackedChanges ? Palette("AccentRose") : Palette("Rule"),
                BorderThickness = new Thickness(para.HasTrackedChanges ? 1 : 0, 0, 0, 1),
                Content = runWrap
            };
            blockBtn.Classes.Add("quiet");
            AutomationProperties.SetName(blockBtn, $"DOCX paragraph {para.AnchorRef}");
            blockBtn.Click += (_, _) =>
            {
                SelectDocxParagraphInPreview(capturedIdx);
                SelectDocumentPreviewAnchor(ArtifactAnchorKind.Paragraph, capturedAnchor, capturedText);
            };
            DocPreviewDocxBlocksPanel.Children.Add(blockBtn);
        }

        foreach (var table in docx.Tables)
        {
            var tblStack = new StackPanel { Spacing = 2, Margin = new Thickness(0, 4, 0, 4) };
            tblStack.Children.Add(new TextBlock
            {
                Text = $"Table ({table.AnchorRef})",
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                Foreground = Palette("SecondaryInk")
            });
            for (int r = 0; r < table.Rows.Count; r++)
            {
                var cells = table.Rows[r];
                var rowGrid = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions(string.Join(",", Enumerable.Repeat("*", Math.Max(1, cells.Count)))),
                    ColumnSpacing = 4
                };
                for (int c = 0; c < cells.Count; c++)
                {
                    var cellBox = new Border
                    {
                        Background = Palette(r == 0 ? "Sidebar" : "Card"),
                        BorderBrush = Palette("Rule"),
                        BorderThickness = new Thickness(1),
                        Padding = new Thickness(5, 3),
                        Child = new TextBlock
                        {
                            Text = cells[c],
                            FontSize = 11,
                            FontWeight = r == 0 ? FontWeight.SemiBold : FontWeight.Normal,
                            TextWrapping = TextWrapping.Wrap
                        }
                    };
                    Grid.SetColumn(cellBox, c);
                    rowGrid.Children.Add(cellBox);
                }
                tblStack.Children.Add(rowGrid);
            }
            DocPreviewDocxBlocksPanel.Children.Add(tblStack);
        }

        if (DocPreviewDocxParagraphPicker is not null)
        {
            _updatingDocPreviewPickers = true;
            try
            {
                DocPreviewDocxParagraphPicker.Items.Clear();
                if (resetElementPosition || _docPreviewActiveDocxParagraphIndex >= docx.Paragraphs.Count)
                    _docPreviewActiveDocxParagraphIndex = 0;

                ComboBoxItem? toSelect = null;
                foreach (var p in docx.Paragraphs)
                {
                    string snippet = p.PlainText.Length > 48 ? p.PlainText[..48] + "…" : p.PlainText;
                    var item = PickerItem($"{p.AnchorRef} ({p.StyleId}): {snippet}", p.Index);
                    DocPreviewDocxParagraphPicker.Items.Add(item);
                    if (p.Index == _docPreviewActiveDocxParagraphIndex)
                        toSelect = item;
                }
                DocPreviewDocxParagraphPicker.SelectedItem = toSelect ?? (DocPreviewDocxParagraphPicker.Items.Count > 0 ? DocPreviewDocxParagraphPicker.Items[0] : null);
            }
            finally
            {
                _updatingDocPreviewPickers = false;
            }
        }

        if (docx.Paragraphs.Count > 0)
        {
            SelectDocxParagraphInPreview(_docPreviewActiveDocxParagraphIndex);
        }
    }

    internal void SelectDocxParagraphInPreview(int paragraphIndex)
    {
        if (_docPreviewModel?.Docx is not { } docx || docx.Paragraphs.Count == 0)
            return;

        var target = docx.Paragraphs.FirstOrDefault(p => p.Index == paragraphIndex) ?? docx.Paragraphs[0];
        _docPreviewActiveDocxParagraphIndex = target.Index;

        if (DocPreviewDocxParagraphPicker is not null && !_updatingDocPreviewPickers)
        {
            _updatingDocPreviewPickers = true;
            try
            {
                foreach (var item in DocPreviewDocxParagraphPicker.Items.OfType<ComboBoxItem>())
                {
                    if (item.Tag is int idx && idx == target.Index)
                    {
                        DocPreviewDocxParagraphPicker.SelectedItem = item;
                        break;
                    }
                }
            }
            finally
            {
                _updatingDocPreviewPickers = false;
            }
        }

        if (DocPreviewDocxParagraphInput is not null)
            DocPreviewDocxParagraphInput.Text = target.PlainText;

        SelectDocumentPreviewAnchor(ArtifactAnchorKind.Paragraph, target.AnchorRef, target.PlainText);
    }

    // ---- 2. XLSX Panel ----

    private void RenderXlsxPreviewPanel(ArtifactPreviewModel model, bool resetElementPosition)
    {
        if (model.Xlsx is not { } xlsx || DocPreviewXlsxSheetPicker is null)
            return;

        if (resetElementPosition || _docPreviewActiveXlsxSheetIndex >= xlsx.Sheets.Count)
            _docPreviewActiveXlsxSheetIndex = 0;

        _updatingDocPreviewPickers = true;
        try
        {
            DocPreviewXlsxSheetPicker.Items.Clear();
            for (int i = 0; i < xlsx.Sheets.Count; i++)
            {
                var sh = xlsx.Sheets[i];
                var item = PickerItem($"{sh.Name} ({sh.Cells.Count} cells)", i);
                DocPreviewXlsxSheetPicker.Items.Add(item);
                if (i == _docPreviewActiveXlsxSheetIndex)
                    DocPreviewXlsxSheetPicker.SelectedItem = item;
            }
        }
        finally
        {
            _updatingDocPreviewPickers = false;
        }

        RenderActiveXlsxSheet();
    }

    private void RenderActiveXlsxSheet()
    {
        if (_docPreviewModel?.Xlsx is not { } xlsx || xlsx.Sheets.Count == 0 ||
            DocPreviewXlsxGridPanel is null || DocPreviewXlsxChartsPanel is null)
            return;

        int sheetIdx = Math.Clamp(_docPreviewActiveXlsxSheetIndex, 0, xlsx.Sheets.Count - 1);
        var sheet = xlsx.Sheets[sheetIdx];

        DocPreviewXlsxGridPanel.Children.Clear();
        int maxRow = Math.Clamp(Math.Max(sheet.MaxRow, 1), 1, 30);
        int maxCol = Math.Clamp(Math.Max(sheet.MaxColumn, 1), 1, 12);

        var cellMap = new Dictionary<(int Row, int Col), XlsxCellPreview>();
        foreach (var c in sheet.Cells)
            cellMap[(c.RowIndex, c.ColumnIndex)] = c;

        var headerRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        headerRow.Children.Add(new Border
        {
            Width = 34,
            Padding = new Thickness(4, 2),
            Background = Palette("Sidebar"),
            Child = new TextBlock { Text = "#", FontSize = 10, FontWeight = FontWeight.SemiBold }
        });
        for (int col = 1; col <= maxCol; col++)
        {
            headerRow.Children.Add(new Border
            {
                Width = 84,
                Padding = new Thickness(4, 2),
                Background = Palette("Sidebar"),
                BorderBrush = Palette("Rule"),
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = ColumnIndexToLetters(col),
                    FontSize = 10,
                    FontWeight = FontWeight.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center
                }
            });
        }
        DocPreviewXlsxGridPanel.Children.Add(headerRow);

        for (int row = 1; row <= maxRow; row++)
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
            line.Children.Add(new Border
            {
                Width = 34,
                Padding = new Thickness(4, 2),
                Background = Palette("Sidebar"),
                Child = new TextBlock
                {
                    Text = row.ToString(CultureInfo.InvariantCulture),
                    FontSize = 10,
                    FontWeight = FontWeight.SemiBold
                }
            });

            for (int col = 1; col <= maxCol; col++)
            {
                string cellRef = $"{ColumnIndexToLetters(col)}{row.ToString(CultureInfo.InvariantCulture)}";
                cellMap.TryGetValue((row, col), out var cell);
                string display = cell?.DisplayValue ?? "";
                bool hasFormula = !string.IsNullOrWhiteSpace(cell?.Formula);

                var btn = new Button
                {
                    Width = 84,
                    MinHeight = 24,
                    Padding = new Thickness(4, 2),
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Background = Palette(hasFormula ? "Blush" : "Card"),
                    BorderBrush = Palette("Rule"),
                    BorderThickness = new Thickness(1),
                    Content = new TextBlock
                    {
                        Text = display,
                        FontSize = 11,
                        FontFamily = new FontFamily("Consolas, monospace"),
                        TextTrimming = TextTrimming.CharacterEllipsis
                    }
                };
                btn.Classes.Add("quiet");
                string capturedSheet = sheet.Name;
                string capturedRef = cellRef;
                XlsxCellPreview? capturedCell = cell;
                AutomationProperties.SetName(btn, $"Cell {sheet.Name}!{cellRef}");
                if (hasFormula)
                    ToolTip.SetTip(btn, $"={cell!.Formula} -> {display}");
                btn.Click += (_, _) => SelectXlsxCellInPreview(capturedSheet, capturedRef, capturedCell);
                line.Children.Add(btn);
            }

            DocPreviewXlsxGridPanel.Children.Add(line);
        }

        // Select first populated cell (or A1)
        var initialCell = sheet.Cells.FirstOrDefault();
        SelectXlsxCellInPreview(sheet.Name, initialCell?.CellRef ?? "A1", initialCell);

        // Render visual embedded charts summary
        DocPreviewXlsxChartsPanel.Children.Clear();
        foreach (var chart in sheet.Charts)
        {
            var chartStack = new StackPanel { Spacing = 4 };
            chartStack.Children.Add(new TextBlock
            {
                Text = $"Chart: {chart.Title} ({chart.ChartKind}) · {(chart.AllReferencesIntact ? "References intact" : "Broken ref")}",
                FontSize = 11,
                FontWeight = FontWeight.SemiBold
            });

            double maxVal = chart.Series
                .SelectMany(static s => s.Values)
                .Select(static v => Math.Abs(v))
                .DefaultIfEmpty(1.0)
                .Max();
            if (maxVal <= 0)
                maxVal = 1.0;

            foreach (var series in chart.Series)
            {
                chartStack.Children.Add(new TextBlock
                {
                    Text = $"{series.Name} ({series.ValuesFormula})",
                    FontSize = 10,
                    Foreground = Palette("SecondaryInk")
                });
                for (int i = 0; i < series.Values.Count; i++)
                {
                    string cat = i < chart.Categories.Count ? chart.Categories[i] : $"#{i + 1}";
                    double val = series.Values[i];
                    double barWidth = Math.Clamp((Math.Abs(val) / maxVal) * 160.0, 4.0, 160.0);
                    var barRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                    barRow.Children.Add(new TextBlock
                    {
                        Text = cat,
                        Width = 72,
                        FontSize = 10,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                    barRow.Children.Add(new Border
                    {
                        Width = barWidth,
                        Height = 10,
                        CornerRadius = new CornerRadius(3),
                        Background = Palette("AccentRose"),
                        VerticalAlignment = VerticalAlignment.Center
                    });
                    barRow.Children.Add(new TextBlock
                    {
                        Text = val.ToString("G6", CultureInfo.InvariantCulture),
                        FontSize = 10,
                        FontFamily = new FontFamily("Consolas, monospace"),
                        VerticalAlignment = VerticalAlignment.Center
                    });
                    chartStack.Children.Add(barRow);
                }
            }

            DocPreviewXlsxChartsPanel.Children.Add(new Border
            {
                Background = Palette("Paper"),
                BorderBrush = Palette("Rule"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 6),
                Child = chartStack
            });
        }
    }

    internal void SelectXlsxCellInPreview(string sheetName, string cellRef, XlsxCellPreview? cell = null)
    {
        if (DocPreviewXlsxCellRefInput is not null)
            DocPreviewXlsxCellRefInput.Text = cellRef;

        if (cell is null && _docPreviewModel?.Xlsx is { } xlsx)
        {
            var sh = xlsx.Sheets.FirstOrDefault(s => string.Equals(s.Name, sheetName, StringComparison.OrdinalIgnoreCase));
            cell = sh?.Cells.FirstOrDefault(c => string.Equals(c.CellRef, cellRef, StringComparison.OrdinalIgnoreCase));
        }

        string formulaOrVal = !string.IsNullOrWhiteSpace(cell?.Formula)
            ? "=" + cell!.Formula!.TrimStart('=')
            : (cell?.DisplayValue ?? "");
        if (DocPreviewXlsxFormulaInput is not null)
            DocPreviewXlsxFormulaInput.Text = formulaOrVal;

        if (DocPreviewXlsxCachedValueLabel is not null)
        {
            DocPreviewXlsxCachedValueLabel.Text = cell is null
                ? $"{sheetName}!{cellRef} · empty"
                : (!string.IsNullOrWhiteSpace(cell.Formula)
                    ? $"{sheetName}!{cellRef} · Formula ={cell.Formula.TrimStart('=')} · Cached value: {cell.DisplayValue}"
                    : $"{sheetName}!{cellRef} · Value: {cell.DisplayValue} ({cell.DataType})");
        }

        SelectDocumentPreviewAnchor(ArtifactAnchorKind.Cell, $"{sheetName}!{cellRef}", cell?.DisplayValue ?? formulaOrVal);
    }

    private static string ColumnIndexToLetters(int colOneBased)
    {
        int n = Math.Max(1, colOneBased);
        var sb = new StringBuilder();
        while (n > 0)
        {
            int rem = (n - 1) % 26;
            sb.Insert(0, (char)('A' + rem));
            n = (n - 1) / 26;
        }
        return sb.ToString();
    }

    // ---- 3. PPTX Panel ----

    private void RenderPptxPreviewPanel(ArtifactPreviewModel model, bool resetElementPosition)
    {
        if (model.Pptx is not { } pptx || DocPreviewPptxSlidePicker is null)
            return;

        if (resetElementPosition || _docPreviewActivePptxSlide > pptx.Slides.Count || _docPreviewActivePptxSlide < 1)
            _docPreviewActivePptxSlide = 1;

        _updatingDocPreviewPickers = true;
        try
        {
            DocPreviewPptxSlidePicker.Items.Clear();
            foreach (var slide in pptx.Slides)
            {
                string titleSnippet = string.IsNullOrWhiteSpace(slide.Title) ? $"Slide {slide.SlideNumber}" : $"Slide {slide.SlideNumber}: {slide.Title}";
                var item = PickerItem(titleSnippet, slide.SlideNumber);
                DocPreviewPptxSlidePicker.Items.Add(item);
                if (slide.SlideNumber == _docPreviewActivePptxSlide)
                    DocPreviewPptxSlidePicker.SelectedItem = item;
            }
        }
        finally
        {
            _updatingDocPreviewPickers = false;
        }

        SelectPptxSlideInPreview(_docPreviewActivePptxSlide);
    }

    internal void SelectPptxSlideInPreview(int slideNumber)
    {
        if (_docPreviewModel?.Pptx is not { } pptx || pptx.Slides.Count == 0)
            return;

        var slide = pptx.Slides.FirstOrDefault(s => s.SlideNumber == slideNumber) ?? pptx.Slides[0];
        _docPreviewActivePptxSlide = slide.SlideNumber;

        if (DocPreviewPptxSlidePicker is not null && !_updatingDocPreviewPickers)
        {
            _updatingDocPreviewPickers = true;
            try
            {
                foreach (var item in DocPreviewPptxSlidePicker.Items.OfType<ComboBoxItem>())
                {
                    if (item.Tag is int num && num == slide.SlideNumber)
                    {
                        DocPreviewPptxSlidePicker.SelectedItem = item;
                        break;
                    }
                }
            }
            finally
            {
                _updatingDocPreviewPickers = false;
            }
        }

        if (DocPreviewPptxPrevButton is not null)
            DocPreviewPptxPrevButton.IsEnabled = slide.SlideNumber > 1;
        if (DocPreviewPptxNextButton is not null)
            DocPreviewPptxNextButton.IsEnabled = slide.SlideNumber < pptx.Slides.Count;

        if (DocPreviewPptxTitleInput is not null)
            DocPreviewPptxTitleInput.Text = slide.Title;
        if (DocPreviewPptxBodyInput is not null)
            DocPreviewPptxBodyInput.Text = slide.BodyText;
        if (DocPreviewPptxNotesInput is not null)
            DocPreviewPptxNotesInput.Text = slide.NotesText;

        _docPreviewLoadedPptxSlideNumber = slide.SlideNumber;
        _docPreviewLoadedPptxTitle = slide.Title ?? "";
        _docPreviewLoadedPptxBodyText = NormalizePptxLineEndings(slide.BodyText);
        _docPreviewLoadedPptxNotes = NormalizePptxLineEndings(slide.NotesText);

        DisposeDocPreviewPptxBitmaps();
        if (DocPreviewPptxCanvas is not null)
        {
            double slideW = Math.Max(1.0, slide.SlideWidthEmu > 0 ? slide.SlideWidthEmu : pptx.SlideWidthEmu);
            double slideH = Math.Max(1.0, slide.SlideHeightEmu > 0 ? slide.SlideHeightEmu : pptx.SlideHeightEmu);
            const double stageW = 480.0;
            const double stageH = 270.0;

            foreach (var shape in slide.Shapes)
            {
                double x = Math.Clamp((shape.OffsetX / slideW) * stageW, 4, stageW - 24);
                double y = Math.Clamp((shape.OffsetY / slideH) * stageH, 4, stageH - 20);
                double w = Math.Clamp((shape.ExtCx / slideW) * stageW, 36, stageW - x);
                double h = Math.Clamp((shape.ExtCy / slideH) * stageH, 22, stageH - y);

                Control visualChild;
                if (shape.IsPicture && !string.IsNullOrWhiteSpace(shape.MediaBase64))
                {
                    try
                    {
                        byte[] imgBytes = Convert.FromBase64String(shape.MediaBase64);
                        using var ms = new MemoryStream(imgBytes, writable: false);
                        var bmp = new Bitmap(ms);
                        _docPreviewPptxBitmaps.Add(bmp);
                        var img = new Image
                        {
                            Source = bmp,
                            Stretch = Stretch.Uniform,
                            Width = Math.Max(16, w - 6),
                            Height = Math.Max(16, h - 6)
                        };
                        AutomationProperties.SetName(img, $"Slide {slide.SlideNumber} placed image {shape.Name}");
                        visualChild = new Border
                        {
                            Width = w,
                            Height = h,
                            BorderBrush = Palette("Rule"),
                            BorderThickness = new Thickness(1),
                            CornerRadius = new CornerRadius(4),
                            Background = Brushes.White,
                            Padding = new Thickness(2),
                            Child = img
                        };
                    }
                    catch (Exception)
                    {
                        visualChild = new TextBlock { Text = $"[Asset: {shape.Name}]", FontSize = 10 };
                    }
                }
                else
                {
                    bool isTitle = string.Equals(shape.Role, "title", StringComparison.OrdinalIgnoreCase);
                    visualChild = new Border
                    {
                        Width = w,
                        Height = h,
                        Padding = new Thickness(4, 2),
                        Child = new TextBlock
                        {
                            Text = shape.Text,
                            FontSize = isTitle ? 14 : 10.5,
                            FontWeight = isTitle ? FontWeight.Bold : FontWeight.Normal,
                            Foreground = Brushes.Black,
                            TextWrapping = TextWrapping.Wrap
                        }
                    };
                }

                Canvas.SetLeft(visualChild, x);
                Canvas.SetTop(visualChild, y);
                DocPreviewPptxCanvas.Children.Add(visualChild);
            }
        }

        SelectDocumentPreviewAnchor(
            ArtifactAnchorKind.Slide,
            slide.SlideNumber.ToString(CultureInfo.InvariantCulture),
            $"{slide.Title}\n{slide.BodyText}".Trim());
    }

    // ---- 4. PDF Panel ----

    private void RenderPdfPreviewPanel(ArtifactPreviewModel model, bool resetElementPosition)
    {
        if (model.Pdf is not { } pdf || DocPreviewPdfPagePicker is null)
            return;

        if (resetElementPosition || _docPreviewActivePdfPage > pdf.Pages.Count || _docPreviewActivePdfPage < 1)
            _docPreviewActivePdfPage = 1;

        _updatingDocPreviewPickers = true;
        try
        {
            DocPreviewPdfPagePicker.Items.Clear();
            foreach (var page in pdf.Pages)
            {
                var item = PickerItem($"Page {page.PageNumber} of {pdf.PageCount}", page.PageNumber);
                DocPreviewPdfPagePicker.Items.Add(item);
                if (page.PageNumber == _docPreviewActivePdfPage)
                    DocPreviewPdfPagePicker.SelectedItem = item;
            }
        }
        finally
        {
            _updatingDocPreviewPickers = false;
        }

        if (pdf.Pages.Count > 0)
            SelectPdfPageInPreview(_docPreviewActivePdfPage);
        else
            DisposeDocPreviewPdfBitmap();
    }

    internal void SelectPdfPageInPreview(int pageNumber)
    {
        if (_docPreviewModel?.Pdf is not { } pdf || pdf.Pages.Count == 0)
            return;

        var page = pdf.Pages.FirstOrDefault(p => p.PageNumber == pageNumber) ?? pdf.Pages[0];
        _docPreviewActivePdfPage = page.PageNumber;

        if (DocPreviewPdfPagePicker is not null && !_updatingDocPreviewPickers)
        {
            _updatingDocPreviewPickers = true;
            try
            {
                foreach (var item in DocPreviewPdfPagePicker.Items.OfType<ComboBoxItem>())
                {
                    if (item.Tag is int num && num == page.PageNumber)
                    {
                        DocPreviewPdfPagePicker.SelectedItem = item;
                        break;
                    }
                }
            }
            finally
            {
                _updatingDocPreviewPickers = false;
            }
        }

        if (DocPreviewPdfPrevButton is not null)
            DocPreviewPdfPrevButton.IsEnabled = page.PageNumber > 1;
        if (DocPreviewPdfNextButton is not null)
            DocPreviewPdfNextButton.IsEnabled = page.PageNumber < pdf.Pages.Count;

        if (DocPreviewPdfPageTextViewer is not null)
        {
            DocPreviewPdfPageTextViewer.Text = page.ExtractedText;
            DocPreviewPdfPageTextViewer.IsVisible = _docPreviewShowExtractedPdfText;
        }

        bool useVector = page.HasVectorPrimitives;
        if (useVector)
        {
            DisposeDocPreviewPdfBitmap();
            if (DocPreviewPdfPageImage is not null)
                DocPreviewPdfPageImage.IsVisible = false;
            if (DocPreviewPdfVectorCanvas is not null)
            {
                DocPreviewPdfVectorCanvas.Page = page;
                DocPreviewPdfVectorCanvas.IsVisible = true;
            }
        }
        else
        {
            if (DocPreviewPdfVectorCanvas is not null)
            {
                DocPreviewPdfVectorCanvas.Page = null;
                DocPreviewPdfVectorCanvas.IsVisible = false;
            }

            byte[]? pngBytes = null;
            int idx = page.PageNumber - 1;
            if (idx >= 0 && idx < _docPreviewPagePngs.Count && _docPreviewPagePngs[idx].Length > 0)
            {
                pngBytes = _docPreviewPagePngs[idx];
            }
            else if (!string.IsNullOrWhiteSpace(page.PreviewPngPath) && File.Exists(page.PreviewPngPath))
            {
                try { pngBytes = File.ReadAllBytes(page.PreviewPngPath); } catch { }
            }
            else if (!string.IsNullOrWhiteSpace(page.PreviewPngBase64))
            {
                try { pngBytes = Convert.FromBase64String(page.PreviewPngBase64); } catch { }
            }
            else if (_docPreviewCurrentBytes.Length > 0)
            {
                try
                {
                    var allPngs = PdfArtifactEngine.RenderAllPagePngs(_docPreviewCurrentBytes);
                    if (idx >= 0 && idx < allPngs.Count)
                        pngBytes = allPngs[idx];
                }
                catch
                {
                }
            }

            if (pngBytes is { Length: > 0 } && DocPreviewPdfPageImage is not null)
            {
                using var ms = new MemoryStream(pngBytes, writable: false);
                var nextBmp = new Bitmap(ms);
                var prevBmp = _docPreviewPdfBitmap;
                _docPreviewPdfBitmap = nextBmp;
                DocPreviewPdfPageImage.Source = nextBmp;
                DocPreviewPdfPageImage.IsVisible = true;
                prevBmp?.Dispose();
            }
            else
            {
                DisposeDocPreviewPdfBitmap();
                if (DocPreviewPdfPageImage is not null)
                    DocPreviewPdfPageImage.IsVisible = false;
            }
        }

        RecomputeAndApplyPdfZoomOnUi(page);

        SelectDocumentPreviewAnchor(
            ArtifactAnchorKind.Page,
            page.PageNumber.ToString(CultureInfo.InvariantCulture),
            page.ExtractedText);
    }

    private void RecomputeAndApplyPdfZoomOnUi(PdfPagePreview? explicitPage = null)
    {
        if (_docPreviewModel?.Format != ArtifactFormat.Pdf || _docPreviewModel.Pdf is not { Pages.Count: > 0 } pdf)
            return;

        var page = explicitPage
            ?? pdf.Pages.FirstOrDefault(p => p.PageNumber == _docPreviewActivePdfPage)
            ?? pdf.Pages[0];

        double effectiveDockW = GetEffectiveInspectorDockWidth();
        double paneConfiguredW = effectiveDockW > 60.0 ? effectiveDockW : DefaultInspectorDockWidth;
        double paneBoundsW = WorkspaceInspectorPane?.Bounds.Width ?? 0;
        double svW = DocPreviewPdfScrollViewer?.Bounds.Width ?? 0;
        double svH = DocPreviewPdfScrollViewer?.Bounds.Height ?? 0;

        bool paneWidthPendingLayout = Math.Abs(paneBoundsW - paneConfiguredW) > 4.0;
        double viewportW = svW > 40 && !paneWidthPendingLayout
            ? svW
            : Math.Max(160.0, paneConfiguredW - 40.0);
        double viewportH = svH > 40 ? svH : 520.0;

        double pageW = page.WidthPt > 10 ? page.WidthPt : 612.0;
        double pageH = page.HeightPt > 10 ? page.HeightPt : 792.0;

        double zoom = _docPreviewZoomMode switch
        {
            PreviewZoomMode.FitWidth => Math.Clamp((viewportW - 24.0) / pageW, 0.45, 2.5),
            PreviewZoomMode.FitPage => Math.Clamp(Math.Min((viewportW - 24.0) / pageW, (viewportH - 24.0) / pageH), 0.35, 2.5),
            PreviewZoomMode.ExplicitZoom => Math.Clamp(_docPreviewExplicitZoom, 0.5, 3.0),
            _ => 1.0
        };

        _docPreviewComputedZoom = zoom;
        if (DocPreviewPdfVectorCanvas is not null)
            DocPreviewPdfVectorCanvas.ZoomFactor = zoom;

        if (DocPreviewPdfPageImage is not null && !page.HasVectorPrimitives)
        {
            if (_docPreviewZoomMode == PreviewZoomMode.ExplicitZoom)
            {
                DocPreviewPdfPageImage.HorizontalAlignment = HorizontalAlignment.Center;
                DocPreviewPdfPageImage.Width = Math.Max(120.0, pageW * zoom);
            }
            else
            {
                DocPreviewPdfPageImage.HorizontalAlignment = HorizontalAlignment.Stretch;
                DocPreviewPdfPageImage.Width = double.NaN;
            }
        }

        if (DocPreviewZoomLabel is not null)
        {
            int pct = (int)Math.Round(zoom * 100.0);
            DocPreviewZoomLabel.Text = $"{pct.ToString(CultureInfo.InvariantCulture)}%";
        }

        if (DocPreviewFitWidthButton is not null)
            DocPreviewFitWidthButton.FontWeight = _docPreviewZoomMode == PreviewZoomMode.FitWidth ? FontWeight.SemiBold : FontWeight.Normal;
        if (DocPreviewFitPageButton is not null)
            DocPreviewFitPageButton.FontWeight = _docPreviewZoomMode == PreviewZoomMode.FitPage ? FontWeight.SemiBold : FontWeight.Normal;
    }

    // ---- 5. Markdown / CSV / Structured / Plain Text Panel ----

    private void RenderTextFamilyPreviewPanel(ArtifactPreviewModel model, bool resetElementPosition)
    {
        if (resetElementPosition)
            _docPreviewTextSourceMode = false;

        if (DocPreviewTextSourceEditor is not null)
            DocPreviewTextSourceEditor.Text = model.SourceText;

        if (DocPreviewRenderedContentPanel is not null)
        {
            DocPreviewRenderedContentPanel.Children.Clear();
            if (model.Format == ArtifactFormat.Csv && model.Csv is { } csv)
            {
                int cols = Math.Max(1, csv.Headers.Count);
                var headerGrid = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions(string.Join(",", Enumerable.Repeat("*", cols))),
                    ColumnSpacing = 4
                };
                for (int c = 0; c < csv.Headers.Count; c++)
                {
                    var hdr = new Border
                    {
                        Background = Palette("Sidebar"),
                        BorderBrush = Palette("Rule"),
                        BorderThickness = new Thickness(1),
                        Padding = new Thickness(5, 3),
                        Child = new TextBlock { Text = csv.Headers[c], FontSize = 11, FontWeight = FontWeight.SemiBold }
                    };
                    Grid.SetColumn(hdr, c);
                    headerGrid.Children.Add(hdr);
                }
                DocPreviewRenderedContentPanel.Children.Add(headerGrid);

                foreach (var row in csv.Rows.Take(50))
                {
                    var rowGrid = new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions(string.Join(",", Enumerable.Repeat("*", cols))),
                        ColumnSpacing = 4
                    };
                    for (int c = 0; c < Math.Min(cols, row.Count); c++)
                    {
                        var cell = new Border
                        {
                            Background = Palette("Card"),
                            BorderBrush = Palette("Rule"),
                            BorderThickness = new Thickness(1),
                            Padding = new Thickness(5, 2),
                            Child = new SelectableTextBlock
                            {
                                Text = row[c],
                                FontSize = 11,
                                FontFamily = new FontFamily("Consolas, monospace"),
                                TextWrapping = TextWrapping.Wrap
                            }
                        };
                        Grid.SetColumn(cell, c);
                        rowGrid.Children.Add(cell);
                    }
                    DocPreviewRenderedContentPanel.Children.Add(rowGrid);
                }
            }
            else if (model.Format == ArtifactFormat.Markdown && model.MarkdownBlocks is { Count: > 0 } mdBlocks)
            {
                foreach (var blk in mdBlocks)
                {
                    bool isHeading = string.Equals(blk.BlockKind, "heading", StringComparison.OrdinalIgnoreCase);
                    bool isCode = string.Equals(blk.BlockKind, "code", StringComparison.OrdinalIgnoreCase);
                    var tb = new SelectableTextBlock
                    {
                        Text = blk.Text,
                        FontSize = isHeading ? Math.Max(12.5, 16 - blk.HeadingLevel) : (isCode ? 11 : 12),
                        FontWeight = isHeading ? FontWeight.Bold : FontWeight.Normal,
                        FontFamily = isCode ? new FontFamily("Consolas, monospace") : FontFamily.Default,
                        TextWrapping = TextWrapping.Wrap
                    };
                    DocPreviewRenderedContentPanel.Children.Add(isCode
                        ? new Border
                        {
                            Background = Palette("Sidebar"),
                            BorderBrush = Palette("Rule"),
                            BorderThickness = new Thickness(1),
                            CornerRadius = new CornerRadius(4),
                            Padding = new Thickness(6, 4),
                            Child = tb
                        }
                        : tb);
                }
            }
            else if (model.Format == ArtifactFormat.StructuredText && model.StructuredEntries is { Count: > 0 } entries)
            {
                foreach (var entry in entries.Take(80))
                {
                    DocPreviewRenderedContentPanel.Children.Add(new SelectableTextBlock
                    {
                        Text = $"{entry.KeyPath} ({entry.ValueKind}, L{entry.LineNumber}): {entry.ValuePreview}",
                        FontSize = 11,
                        FontFamily = new FontFamily("Consolas, monospace"),
                        TextWrapping = TextWrapping.Wrap
                    });
                }
            }
            else
            {
                DocPreviewRenderedContentPanel.Children.Add(new SelectableTextBlock
                {
                    Text = model.PlainText,
                    FontSize = 12,
                    FontFamily = new FontFamily("Consolas, monospace"),
                    TextWrapping = TextWrapping.Wrap
                });
            }
        }

        SetDocumentPreviewTextMode(_docPreviewTextSourceMode);
        string firstLine = (model.SourceText ?? "").Split('\n').FirstOrDefault()?.TrimEnd('\r') ?? "";
        SelectDocumentPreviewAnchor(ArtifactAnchorKind.LineRange, "L1-L1", firstLine);
    }

    internal void SetDocumentPreviewTextMode(bool sourceMode)
    {
        _docPreviewTextSourceMode = sourceMode;
        if (DocPreviewRenderedContainer is not null)
            DocPreviewRenderedContainer.IsVisible = !sourceMode;
        if (DocPreviewTextSourceEditor is not null)
            DocPreviewTextSourceEditor.IsVisible = sourceMode;
    }

    // ==================== Selection, Annotations, Editing, Compare, Ask Model & Export ====================

    internal void SelectDocumentPreviewAnchor(ArtifactAnchorKind anchorKind, string anchorRef, string? selectedText = null)
    {
        _docPreviewSelectedAnchorKind = anchorKind;
        _docPreviewSelectedAnchorRef = anchorRef;
        _docPreviewSelectedText = selectedText;

        if (DocPreviewAnchorKindPicker is not null && !_updatingDocPreviewPickers)
        {
            _updatingDocPreviewPickers = true;
            try
            {
                foreach (var item in DocPreviewAnchorKindPicker.Items.OfType<ComboBoxItem>())
                {
                    if (item.Tag is ArtifactAnchorKind k && k == anchorKind)
                    {
                        DocPreviewAnchorKindPicker.SelectedItem = item;
                        break;
                    }
                }
            }
            finally
            {
                _updatingDocPreviewPickers = false;
            }
        }

        if (DocPreviewAnchorRefInput is not null)
            DocPreviewAnchorRefInput.Text = anchorRef;

        if (DocPreviewSelectionChipLabel is not null)
        {
            DocPreviewSelectionChipLabel.Text = string.IsNullOrWhiteSpace(anchorRef)
                ? "Whole document"
                : $"{ArtifactFormatters.FormatAnchorKind(anchorKind)} · {anchorRef}";
        }
    }

    private void RenderDocumentPreviewAnnotationsList()
    {
        if (DocPreviewAnnotationsListPanel is null)
            return;

        DocPreviewAnnotationsListPanel.Children.Clear();
        foreach (var ann in _docPreviewAnnotations)
        {
            var header = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            header.Children.Add(new TextBlock
            {
                Text = $"{ArtifactFormatters.FormatAnchorKind(ann.AnchorKind)} {ann.AnchorRef} · v{ann.RevisionNumber}",
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            header.Children.Add(WorkspaceDialogs.CreateBadge(
                ann.IsStale ? "Stale" : "Active",
                highlight: ann.IsStale));

            var stack = new StackPanel
            {
                Spacing = 2,
                Children =
                {
                    header,
                    new SelectableTextBlock
                    {
                        Text = ann.Note,
                        FontSize = 11.5,
                        TextWrapping = TextWrapping.Wrap
                    }
                }
            };

            DocPreviewAnnotationsListPanel.Children.Add(new Border
            {
                Tag = ann,
                Background = Palette(ann.IsStale ? "Blush" : "Paper"),
                BorderBrush = Palette(ann.IsStale ? "AccentRose" : "Rule"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(8, 5),
                Child = stack
            });
        }
    }

    private void ShowDocumentPreviewUnsupportedBanner(UnsupportedEditExplanation explanation)
    {
        string detail = explanation.Reasons.Count > 0
            ? $"{explanation.Summary} ({string.Join(" ", explanation.Reasons)})"
            : explanation.Summary;

        if (DocPreviewUnsupportedLabel is not null)
            DocPreviewUnsupportedLabel.Text = detail;
        if (DocPreviewUnsupportedBanner is not null)
            DocPreviewUnsupportedBanner.IsVisible = true;
    }

    internal async Task<ArtifactRevisionRecord?> SaveDocxParagraphEditInPreviewAsync(
        int? paragraphIndex = null,
        string? newText = null,
        bool? trackChanges = null)
    {
        var worker = EnsureDocumentWorkerClient();
        if (worker is null || _workspaceStore is null || _docPreviewModel?.Format != ArtifactFormat.Docx)
            throw new WorkspaceValidationException("invalid_state", "Open a DOCX document in Document Preview first.");

        int targetIdx = paragraphIndex ?? _docPreviewActiveDocxParagraphIndex;
        string updatedText = newText ?? DocPreviewDocxParagraphInput?.Text ?? "";
        bool track = trackChanges ?? (DocPreviewDocxTrackChangesToggle?.IsChecked != false);

        var opsJson = JsonSerializer.SerializeToElement(new DocxRevisionOperations(
            ParagraphEdits:
            [
                new DocxParagraphEditSpec(
                    ParagraphIndex: targetIdx,
                    NewText: updatedText,
                    TrackChanges: track,
                    Author: "User")
            ]), DocumentWorkerProtocol.JsonOptions);

        string title = _docPreviewArtifact?.Title ?? _docPreviewSource?.Title ?? "Document";
        string fileName = _docPreviewArtifact?.FileName ?? _docPreviewSource?.FileName ?? "document.docx";
        var revised = await worker.ReviseArtifactAsync(
            ArtifactFormat.Docx,
            title,
            fileName,
            _docPreviewCurrentBytes,
            operations: opsJson);

        if (revised.UnsupportedEdit is { IsSupported: false } unsup)
        {
            ShowDocumentPreviewUnsupportedBanner(unsup);
            RecordDiagnostic("doc_preview", "unsupported_edit");
            return null;
        }

        var (art, _) = await EnsureCurrentPreviewArtifactAsync();
        var (_, savedRev) = await InStorageAsync(() => _workspaceStore.AddArtifactRevision(
            artifactId: art.Id,
            bytes: revised.ArtifactBytes,
            authorKind: ArtifactAuthorKind.User,
            authorLabel: "User",
            operationKind: "user_edit_docx",
            changeSummary: $"Edited paragraph p{targetIdx}" + (track ? " (tracked)" : ""),
            pagePreviewPngs: revised.PagePreviewPngs));

        await OpenArtifactInDocumentPreviewAsync(art.Id, savedRev.RevisionNumber);
        SelectDocxParagraphInPreview(targetIdx);
        RecordDiagnostic("doc_preview", "saved_revision");
        return savedRev;
    }

    internal async Task<ArtifactRevisionRecord?> SaveXlsxCellEditInPreviewAsync(
        string? sheetName = null,
        string? cellRef = null,
        string? rawInput = null)
    {
        var worker = EnsureDocumentWorkerClient();
        if (worker is null || _workspaceStore is null || _docPreviewModel?.Xlsx is not { } xlsx || xlsx.Sheets.Count == 0)
            throw new WorkspaceValidationException("invalid_state", "Open an XLSX workbook in Document Preview first.");

        string targetSheet = !string.IsNullOrWhiteSpace(sheetName)
            ? sheetName.Trim()
            : xlsx.Sheets[Math.Clamp(_docPreviewActiveXlsxSheetIndex, 0, xlsx.Sheets.Count - 1)].Name;
        string targetCell = (!string.IsNullOrWhiteSpace(cellRef) ? cellRef : DocPreviewXlsxCellRefInput?.Text ?? "A1").Trim().ToUpperInvariant();
        string input = rawInput ?? DocPreviewXlsxFormulaInput?.Text ?? "";

        bool isFormula = input.StartsWith('=');
        var opsJson = JsonSerializer.SerializeToElement(new XlsxRevisionOperations(
            CellUpdates:
            [
                new XlsxCellUpdateSpec(
                    SheetName: targetSheet,
                    CellRef: targetCell,
                    Value: isFormula ? null : input,
                    Formula: isFormula ? input[1..] : null)
            ]), DocumentWorkerProtocol.JsonOptions);

        string title = _docPreviewArtifact?.Title ?? _docPreviewSource?.Title ?? "Workbook";
        string fileName = _docPreviewArtifact?.FileName ?? _docPreviewSource?.FileName ?? "workbook.xlsx";
        var revised = await worker.ReviseArtifactAsync(
            ArtifactFormat.Xlsx,
            title,
            fileName,
            _docPreviewCurrentBytes,
            operations: opsJson);

        if (revised.UnsupportedEdit is { IsSupported: false } unsup)
        {
            ShowDocumentPreviewUnsupportedBanner(unsup);
            RecordDiagnostic("doc_preview", "unsupported_edit");
            return null;
        }

        var (art, _) = await EnsureCurrentPreviewArtifactAsync();
        var (_, savedRev) = await InStorageAsync(() => _workspaceStore.AddArtifactRevision(
            artifactId: art.Id,
            bytes: revised.ArtifactBytes,
            authorKind: ArtifactAuthorKind.User,
            authorLabel: "User",
            operationKind: "user_edit_xlsx",
            changeSummary: $"Updated {targetSheet}!{targetCell}",
            pagePreviewPngs: revised.PagePreviewPngs));

        await OpenArtifactInDocumentPreviewAsync(art.Id, savedRev.RevisionNumber);
        SelectXlsxCellInPreview(targetSheet, targetCell);
        RecordDiagnostic("doc_preview", "saved_revision");
        return savedRev;
    }

    private static string NormalizePptxLineEndings(string? text) =>
        (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n');

    private static bool ContainsMarkdownPipeTable(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || !text.Contains('|'))
            return false;

        foreach (string rawLine in text.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Contains('|') && line.Contains("---", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    internal async Task<ArtifactRevisionRecord?> SavePptxSlideEditInPreviewAsync(
        int? slideNumber = null,
        string? newTitle = null,
        string? newBody = null,
        string? newNotes = null)
    {
        var worker = EnsureDocumentWorkerClient();
        if (worker is null || _workspaceStore is null || _docPreviewModel?.Format != ArtifactFormat.Pptx)
            throw new WorkspaceValidationException("invalid_state", "Open a PPTX deck in Document Preview first.");

        int targetSlide = slideNumber ?? _docPreviewActivePptxSlide;
        bool matchesLoadedSlide = targetSlide == _docPreviewLoadedPptxSlideNumber;
        var modelSlide = _docPreviewModel.Pptx?.Slides.FirstOrDefault(s => s.SlideNumber == targetSlide);

        string? effectiveTitle;
        if (newTitle is not null)
        {
            effectiveTitle = newTitle;
        }
        else if (matchesLoadedSlide && DocPreviewPptxTitleInput is not null)
        {
            string uiTitle = DocPreviewPptxTitleInput.Text ?? "";
            string baselineTitle = _docPreviewLoadedPptxTitle ?? modelSlide?.Title ?? "";
            effectiveTitle = string.Equals(uiTitle, baselineTitle, StringComparison.Ordinal) ? null : uiTitle;
        }
        else
        {
            effectiveTitle = null;
        }

        string? effectiveBody;
        if (newBody is not null)
        {
            effectiveBody = NormalizePptxLineEndings(newBody);
        }
        else if (matchesLoadedSlide && DocPreviewPptxBodyInput is not null)
        {
            string uiBody = NormalizePptxLineEndings(DocPreviewPptxBodyInput.Text);
            string baselineBody = _docPreviewLoadedPptxBodyText ?? NormalizePptxLineEndings(modelSlide?.BodyText);
            effectiveBody = string.Equals(uiBody, baselineBody, StringComparison.Ordinal) ? null : uiBody;
        }
        else
        {
            effectiveBody = null;
        }

        string? effectiveNotes;
        if (newNotes is not null)
        {
            effectiveNotes = newNotes;
        }
        else if (matchesLoadedSlide && DocPreviewPptxNotesInput is not null)
        {
            string uiNotes = NormalizePptxLineEndings(DocPreviewPptxNotesInput.Text);
            string baselineNotes = _docPreviewLoadedPptxNotes ?? NormalizePptxLineEndings(modelSlide?.NotesText);
            effectiveNotes = string.Equals(uiNotes, baselineNotes, StringComparison.Ordinal) ? null : DocPreviewPptxNotesInput.Text;
        }
        else
        {
            effectiveNotes = null;
        }

        // If user clicked Save without modifying Title, Body, or Notes, pass current title so RevisePptx has a valid target field without touching body/tables
        if (effectiveTitle is null && effectiveBody is null && effectiveNotes is null)
        {
            effectiveTitle = matchesLoadedSlide
                ? (DocPreviewPptxTitleInput?.Text ?? modelSlide?.Title ?? "")
                : (modelSlide?.Title ?? "");
        }

        string[]? bullets = effectiveBody is not null && !ContainsMarkdownPipeTable(effectiveBody)
            ? effectiveBody.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : null;

        var opsJson = JsonSerializer.SerializeToElement(new PptxRevisionOperations(
            SlideEdits:
            [
                new PptxSlideEditSpec(
                    SlideNumber: targetSlide,
                    NewTitle: effectiveTitle,
                    NewBullets: bullets,
                    NewBodyText: effectiveBody,
                    NewNotes: effectiveNotes)
            ]), DocumentWorkerProtocol.JsonOptions);

        string title = _docPreviewArtifact?.Title ?? _docPreviewSource?.Title ?? "Presentation";
        string fileName = _docPreviewArtifact?.FileName ?? _docPreviewSource?.FileName ?? "deck.pptx";
        var revised = await worker.ReviseArtifactAsync(
            ArtifactFormat.Pptx,
            title,
            fileName,
            _docPreviewCurrentBytes,
            operations: opsJson);

        if (revised.UnsupportedEdit is { IsSupported: false } unsup)
        {
            ShowDocumentPreviewUnsupportedBanner(unsup);
            RecordDiagnostic("doc_preview", "unsupported_edit");
            return null;
        }

        var (art, _) = await EnsureCurrentPreviewArtifactAsync();
        var (_, savedRev) = await InStorageAsync(() => _workspaceStore.AddArtifactRevision(
            artifactId: art.Id,
            bytes: revised.ArtifactBytes,
            authorKind: ArtifactAuthorKind.User,
            authorLabel: "User",
            operationKind: "user_edit_pptx",
            changeSummary: $"Edited slide {targetSlide}",
            pagePreviewPngs: revised.PagePreviewPngs));

        await OpenArtifactInDocumentPreviewAsync(art.Id, savedRev.RevisionNumber);
        SelectPptxSlideInPreview(targetSlide);
        RecordDiagnostic("doc_preview", "saved_revision");
        return savedRev;
    }

    internal async Task<ArtifactRevisionRecord?> SavePdfTextEditInPreviewAsync(
        int? pageNumber = null,
        string? findText = null,
        string? replaceText = null)
    {
        var worker = EnsureDocumentWorkerClient();
        if (worker is null || _workspaceStore is null || _docPreviewModel?.Format != ArtifactFormat.Pdf)
            throw new WorkspaceValidationException("invalid_state", "Open a PDF document in Document Preview first.");

        int targetPage = pageNumber ?? _docPreviewActivePdfPage;
        string find = findText ?? DocPreviewPdfFindInput?.Text ?? "";
        string replace = replaceText ?? DocPreviewPdfReplaceInput?.Text ?? "";
        if (string.IsNullOrEmpty(find))
            throw new WorkspaceValidationException("invalid_argument", "Enter the PDF text to find before applying an edit.");

        var opsJson = JsonSerializer.SerializeToElement(new PdfRevisionOperations(
            TextEdits:
            [
                new PdfTextEditSpec(PageNumber: targetPage, FindText: find, ReplaceText: replace)
            ]), DocumentWorkerProtocol.JsonOptions);

        string title = _docPreviewArtifact?.Title ?? _docPreviewSource?.Title ?? "Document";
        string fileName = _docPreviewArtifact?.FileName ?? _docPreviewSource?.FileName ?? "document.pdf";
        var revised = await worker.ReviseArtifactAsync(
            ArtifactFormat.Pdf,
            title,
            fileName,
            _docPreviewCurrentBytes,
            operations: opsJson);

        if (revised.UnsupportedEdit is { IsSupported: false } unsup)
        {
            ShowDocumentPreviewUnsupportedBanner(unsup);
            RecordDiagnostic("doc_preview", "unsupported_pdf_edit");
            return null;
        }

        var (art, _) = await EnsureCurrentPreviewArtifactAsync();
        var (_, savedRev) = await InStorageAsync(() => _workspaceStore.AddArtifactRevision(
            artifactId: art.Id,
            bytes: revised.ArtifactBytes,
            authorKind: ArtifactAuthorKind.User,
            authorLabel: "User",
            operationKind: "user_edit_pdf",
            changeSummary: $"Updated text on PDF page {targetPage}",
            pagePreviewPngs: revised.PagePreviewPngs));

        await OpenArtifactInDocumentPreviewAsync(art.Id, savedRev.RevisionNumber);
        SelectPdfPageInPreview(targetPage);
        RecordDiagnostic("doc_preview", "saved_revision");
        return savedRev;
    }

    internal async Task<ArtifactRevisionRecord?> SaveTextEditInPreviewAsync(string? newContent = null)
    {
        var worker = EnsureDocumentWorkerClient();
        if (worker is null || _workspaceStore is null || _docPreviewModel is not { } model)
            throw new WorkspaceValidationException("invalid_state", "Open a text, Markdown, or CSV document in Document Preview first.");

        string content = newContent ?? DocPreviewTextSourceEditor?.Text ?? "";
        string title = _docPreviewArtifact?.Title ?? _docPreviewSource?.Title ?? model.Title;
        string fileName = _docPreviewArtifact?.FileName ?? _docPreviewSource?.FileName ?? model.FileName;

        var revised = await worker.ReviseArtifactAsync(
            model.Format,
            title,
            fileName,
            _docPreviewCurrentBytes,
            content: content);

        if (revised.UnsupportedEdit is { IsSupported: false } unsup)
        {
            ShowDocumentPreviewUnsupportedBanner(unsup);
            RecordDiagnostic("doc_preview", "unsupported_edit");
            return null;
        }

        var (art, _) = await EnsureCurrentPreviewArtifactAsync();
        var (_, savedRev) = await InStorageAsync(() => _workspaceStore.AddArtifactRevision(
            artifactId: art.Id,
            bytes: revised.ArtifactBytes,
            authorKind: ArtifactAuthorKind.User,
            authorLabel: "User",
            operationKind: "user_edit_text",
            changeSummary: $"Edited {ArtifactFormatters.FormatBadgeLabel(model.Format)} content",
            pagePreviewPngs: revised.PagePreviewPngs));

        await OpenArtifactInDocumentPreviewAsync(art.Id, savedRev.RevisionNumber);
        RecordDiagnostic("doc_preview", "saved_revision");
        return savedRev;
    }

    internal async Task SwitchDocumentPreviewRevisionAsync(int revisionNumber)
    {
        if (_docPreviewArtifact is not { } art)
            return;

        await OpenArtifactInDocumentPreviewAsync(art.Id, revisionNumber);
    }

    internal async Task<ArtifactRevisionComparisonResult> CompareArtifactRevisionsInPreviewAsync(
        int? leftRevision = null,
        int? rightRevision = null)
    {
        var worker = EnsureDocumentWorkerClient();
        if (_workspaceStore is null || worker is null || _docPreviewArtifact is not { } art)
            throw new WorkspaceValidationException("invalid_state", "Select an artifact with at least two revisions to compare.");

        int left = leftRevision
            ?? (DocPreviewCompareLeftPicker?.SelectedItem as ComboBoxItem)?.Tag as int?
            ?? Math.Max(1, art.CurrentRevisionNumber - 1);
        int right = rightRevision
            ?? (DocPreviewCompareRightPicker?.SelectedItem as ComboBoxItem)?.Tag as int?
            ?? art.CurrentRevisionNumber;

        var (leftBytes, rightBytes) = await InStorageAsync(() =>
            (_workspaceStore.ReadArtifactRevisionBytes(art.Id, left),
             _workspaceStore.ReadArtifactRevisionBytes(art.Id, right)));

        var cmp = await worker.CompareRevisionsAsync(
            art.Id,
            art.Format,
            art.FileName,
            left,
            leftBytes,
            right,
            rightBytes);

        SetDocumentPreviewDrawerInUi(PreviewActiveDrawer.Compare);
        if (DocPreviewCompareSummaryLabel is not null)
            DocPreviewCompareSummaryLabel.Text = $"v{cmp.LeftRevisionNumber} -> v{cmp.RightRevisionNumber}: {cmp.Summary}";
        if (DocPreviewCompareOutputViewer is not null)
            DocPreviewCompareOutputViewer.Text = cmp.ReadableDiffText;

        RecordDiagnostic("doc_preview", "compared");
        return cmp;
    }

    internal async Task<ArtifactAnnotation?> AddArtifactAnnotationInPreviewAsync(
        ArtifactAnchorKind? anchorKind = null,
        string? anchorRef = null,
        string? note = null,
        ArtifactRect? rect = null)
    {
        var worker = EnsureDocumentWorkerClient();
        if (_workspaceStore is null || worker is null || _docPreviewModel is not { } model)
            throw new WorkspaceValidationException("invalid_state", "Open a document in Document Preview first.");

        ArtifactAnchorKind effectiveKind = anchorKind
            ?? (DocPreviewAnchorKindPicker?.SelectedItem as ComboBoxItem)?.Tag as ArtifactAnchorKind?
            ?? _docPreviewSelectedAnchorKind;

        string effectiveRef = (!string.IsNullOrWhiteSpace(anchorRef)
            ? anchorRef
            : (!string.IsNullOrWhiteSpace(DocPreviewAnchorRefInput?.Text)
                ? DocPreviewAnchorRefInput!.Text
                : _docPreviewSelectedAnchorRef ?? DefaultAnchorForFormat(model.Format))).Trim();

        string effectiveNote = (note ?? DocPreviewAnnotationNoteInput?.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(effectiveNote))
            throw new WorkspaceValidationException("invalid_argument", "Enter an annotation note before saving.");

        // For PDFs, user-added anchored page annotations ALSO embed /Annot (/Rect + /Contents) into v(N+1) and re-render the page PNG!
        if (model.Format == ArtifactFormat.Pdf)
        {
            int pageNum = ParsePageNumberFromAnchor(effectiveRef, _docPreviewActivePdfPage);
            var effectiveRect = rect ?? new ArtifactRect(72, 680, 220, 36);
            var opsJson = JsonSerializer.SerializeToElement(new PdfRevisionOperations(
                AddAnnotations:
                [
                    new PdfAnnotationSpec(
                        PageNumber: pageNum,
                        Contents: effectiveNote,
                        Author: "User",
                        Subtype: "Text",
                        X: effectiveRect.X,
                        Y: effectiveRect.Y,
                        Width: effectiveRect.Width,
                        Height: effectiveRect.Height)
                ]), DocumentWorkerProtocol.JsonOptions);

            string title = _docPreviewArtifact?.Title ?? _docPreviewSource?.Title ?? model.Title;
            string fileName = _docPreviewArtifact?.FileName ?? _docPreviewSource?.FileName ?? model.FileName;
            var revised = await worker.ReviseArtifactAsync(
                ArtifactFormat.Pdf,
                title,
                fileName,
                _docPreviewCurrentBytes,
                operations: opsJson);

            if (revised.UnsupportedEdit is { IsSupported: false } unsup)
            {
                ShowDocumentPreviewUnsupportedBanner(unsup);
                RecordDiagnostic("doc_preview", "unsupported_pdf_edit");
                return null;
            }

            var (pdfArt, _) = await EnsureCurrentPreviewArtifactAsync();
            var (_, newPdfRev, createdPdfAnn) = await InStorageAsync(() =>
            {
                var (uArt, sRev) = _workspaceStore.AddArtifactRevision(
                    artifactId: pdfArt.Id,
                    bytes: revised.ArtifactBytes,
                    authorKind: ArtifactAuthorKind.User,
                    authorLabel: "User",
                    operationKind: "user_annotate_pdf",
                    changeSummary: $"Added anchored PDF annotation on page {pageNum}",
                    pagePreviewPngs: revised.PagePreviewPngs);
                var ann = _workspaceStore.AddArtifactAnnotation(
                    artifactId: uArt.Id,
                    anchorKind: ArtifactAnchorKind.Page,
                    anchorRef: pageNum.ToString(CultureInfo.InvariantCulture),
                    note: effectiveNote,
                    revisionNumber: sRev.RevisionNumber,
                    selectedText: _docPreviewSelectedText,
                    rect: effectiveRect,
                    author: "User");
                return (uArt, sRev, ann);
            });

            if (DocPreviewAnnotationNoteInput is not null)
                DocPreviewAnnotationNoteInput.Text = "";

            await OpenArtifactInDocumentPreviewAsync(pdfArt.Id, newPdfRev.RevisionNumber);
            SelectPdfPageInPreview(pageNum);
            RecordDiagnostic("doc_preview", "annotated");
            return createdPdfAnn;
        }

        var (art, activeRev) = await EnsureCurrentPreviewArtifactAsync();
        string? matchedSelText = string.Equals(effectiveRef, _docPreviewSelectedAnchorRef, StringComparison.OrdinalIgnoreCase)
            ? _docPreviewSelectedText
            : null;
        var savedAnn = await InStorageAsync(() => _workspaceStore.AddArtifactAnnotation(
            artifactId: art.Id,
            anchorKind: effectiveKind,
            anchorRef: effectiveRef,
            note: effectiveNote,
            revisionNumber: activeRev.RevisionNumber,
            selectedText: matchedSelText,
            rect: rect,
            author: "User"));

        _docPreviewAnnotations = await InStorageAsync(() => _workspaceStore.ListArtifactAnnotations(art.Id));
        if (DocPreviewAnnotationNoteInput is not null)
            DocPreviewAnnotationNoteInput.Text = "";
        RenderDocumentPreviewAnnotationsList();
        RecordDiagnostic("doc_preview", "annotated");
        return savedAnn;
    }

    internal async Task<IReadOnlyList<ConversationArtifactCard>> SendTargetedAskModelRevisionFromPreviewAsync(string? instruction = null)
    {
        var coordinator = EnsureChatArtifactCoordinator();
        if (_workspaceStore is null || _store is null || coordinator is null || _docPreviewModel is null)
            throw new WorkspaceValidationException("invalid_state", "Open a document in Document Preview first.");

        string promptText = (instruction ?? DocPreviewAskModelInput?.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(promptText))
            throw new WorkspaceValidationException("invalid_argument", "Describe the targeted revision for the selected anchor first.");

        var (art, _) = await EnsureCurrentPreviewArtifactAsync();
        var thread = _thread ?? await InStorageAsync(() => ResolveOrCreateScopedThread(_activeProject?.Id));
        var connection = SelectedConnection;
        string? anchor = !string.IsNullOrWhiteSpace(DocPreviewAnchorRefInput?.Text)
            ? DocPreviewAnchorRefInput!.Text.Trim()
            : _docPreviewSelectedAnchorRef;
        string? selText = _docPreviewSelectedText;

        IReadOnlyList<ConversationArtifactCard> emittedCards;
        if (_activeSurfaceMode == WorkSurfaceMode.Work &&
            _activeProject is { RootPath.Length: > 0 } proj &&
            EnsureWorkAgentRunner() is { } workRunner)
        {
            string? reusableDraftTaskId =
                _selectedWorkTask is { Status: WorkTaskStatus.Pending, Steps.Count: 0, Approvals.Count: 0 } emptyDraft &&
                string.Equals(emptyDraft.ProjectId, proj.Id, StringComparison.Ordinal)
                    ? emptyDraft.Id
                    : null;

            var workRes = await Task.Run(() => workRunner.RunPromptAsync(new WorkPromptRequest(
                ProjectId: proj.Id,
                Prompt: promptText,
                ThreadId: thread.Id,
                TaskId: reusableDraftTaskId,
                Connection: connection,
                ConnectionId: connection.Id,
                Model: connection.Model,
                Policy: _selectedWorkExecutionPolicy,
                TargetArtifactId: art.Id,
                SelectionAnchor: anchor,
                SelectedText: selText,
                WaitForLiveApproval: true)));

            emittedCards = workRes.ArtifactCards ?? [];
            var turns = await InStorageAsync(() => _store.GetTurns(thread.Id));
            RenderTurns(turns, scrollToEnd: false);
            await RefreshThreadListAsync();
            await RefreshWorkSurfaceAsync(preferTaskId: workRes.TaskId);
        }
        else
        {
            var provider = await PrepareEffectiveProviderAsync(connection);
            var chatRes = await Task.Run(() => coordinator.RunTurnAsync(new ChatArtifactTurnRequest(
                ThreadId: thread.Id,
                Prompt: promptText,
                Connection: connection,
                ConnectionId: connection.Id,
                ProjectId: _currentThreadIsPrivate ? null : _activeProject?.Id,
                TargetArtifactId: art.Id,
                SelectionAnchor: anchor,
                SelectedText: selText,
                ModelProviderOverride: provider as IWorkModelProvider)));

            emittedCards = chatRes.ArtifactCards;
            var snapshot = await InStorageAsync(() =>
                (Thread: _store.ListThreads().First(t => t.Id == thread.Id),
                 Turns: _store.GetTurns(thread.Id)));
            _thread = snapshot.Thread;
            ThreadHeading.Text = snapshot.Thread.Title;
            RenderTurns(snapshot.Turns, scrollToEnd: true);
            await RefreshThreadListAsync();
        }

        if (DocPreviewAskModelInput is not null)
            DocPreviewAskModelInput.Text = "";

        string targetArtifactToOpen = emittedCards.LastOrDefault()?.ArtifactId ?? art.Id;
        int? targetRevisionToOpen = emittedCards.LastOrDefault()?.RevisionNumber;
        await OpenArtifactInDocumentPreviewAsync(targetArtifactToOpen, targetRevisionToOpen);
        RecordDiagnostic("doc_preview", "ask_model");
        return emittedCards;
    }

    internal async Task<(string ExportedPath, long ByteLength, string Sha256, IReadOnlyList<string> Warnings)> ExportCurrentDocumentPreviewAsync(
        string destinationPath,
        int? revisionNumber = null,
        bool allowOverwriteOriginal = false)
    {
        if (_workspaceStore is null || _docPreviewModel is null)
            throw new WorkspaceValidationException("invalid_state", "Open a document in Document Preview before exporting.");

        var (art, _) = await EnsureCurrentPreviewArtifactAsync();
        int revNum = revisionNumber ?? _docPreviewActiveRevision;

        try
        {
            var exported = await InStorageAsync(() =>
                _workspaceStore.ExportArtifactRevision(art.Id, revNum, destinationPath, allowOverwriteOriginal));
            RecordDiagnostic("doc_preview", "exported");
            return exported;
        }
        catch (WorkspaceValidationException ex) when (ex.ErrorCode == "overwrite_original_denied")
        {
            if (DocPreviewUnsupportedLabel is not null)
                DocPreviewUnsupportedLabel.Text = ex.Message;
            if (DocPreviewUnsupportedBanner is not null)
                DocPreviewUnsupportedBanner.IsVisible = true;
            RecordDiagnostic("doc_preview", "export_blocked");
            throw;
        }
    }

    private static string DefaultAnchorForFormat(ArtifactFormat format) => format switch
    {
        ArtifactFormat.Docx => "p1",
        ArtifactFormat.Xlsx => "A1",
        ArtifactFormat.Pptx => "1",
        ArtifactFormat.Pdf => "1",
        _ => "L1-L1"
    };

    private static int ParsePageNumberFromAnchor(string anchorRef, int fallbackPage)
    {
        string digits = new string(anchorRef.Where(char.IsAsciiDigit).ToArray());
        if (int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed >= 1)
            return parsed;
        return Math.Max(1, fallbackPage);
    }

    // ==================== XAML Event Handlers ====================

    private void DocPreviewArtifactPickerSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingDocPreviewPickers || _closing)
            return;

        if (DocPreviewArtifactPicker?.SelectedItem is ComboBoxItem { Tag: string artId } &&
            !string.Equals(artId, _docPreviewArtifact?.Id, StringComparison.Ordinal))
        {
            StartAction(() => OpenArtifactInDocumentPreviewAsync(artId));
        }
    }

    private void DocPreviewRevisionPickerSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingDocPreviewPickers || _closing)
            return;

        if (DocPreviewRevisionPicker?.SelectedItem is ComboBoxItem { Tag: int revNum } &&
            _docPreviewArtifact is not null &&
            revNum != _docPreviewActiveRevision)
        {
            StartAction(() => SwitchDocumentPreviewRevisionAsync(revNum));
        }
    }

    private void DocPreviewEditToggleClicked(object? sender, RoutedEventArgs e)
    {
        SetDocumentPreviewDrawerInUi(
            _docPreviewActiveDrawer == PreviewActiveDrawer.Edit
                ? PreviewActiveDrawer.None
                : PreviewActiveDrawer.Edit);
    }

    private void DocPreviewCommentToggleClicked(object? sender, RoutedEventArgs e)
    {
        SetDocumentPreviewDrawerInUi(
            _docPreviewActiveDrawer == PreviewActiveDrawer.Comment
                ? PreviewActiveDrawer.None
                : PreviewActiveDrawer.Comment);
    }

    private void DocPreviewCompareToggleClicked(object? sender, RoutedEventArgs e)
    {
        if (_docPreviewActiveDrawer == PreviewActiveDrawer.Compare)
        {
            SetDocumentPreviewDrawerInUi(PreviewActiveDrawer.None);
            return;
        }

        if (_docPreviewArtifact is not null && _docPreviewRevisions.Count >= 2)
        {
            StartAction(async () => { _ = await CompareArtifactRevisionsInPreviewAsync(); });
        }
        else
        {
            SetDocumentPreviewDrawerInUi(PreviewActiveDrawer.Compare);
        }
    }

    private void DocPreviewAskAiToggleClicked(object? sender, RoutedEventArgs e)
    {
        SetDocumentPreviewDrawerInUi(
            _docPreviewActiveDrawer == PreviewActiveDrawer.AskAi
                ? PreviewActiveDrawer.None
                : PreviewActiveDrawer.AskAi);
    }

    private void DocPreviewDrawerCloseClicked(object? sender, RoutedEventArgs e) =>
        SetDocumentPreviewDrawerInUi(PreviewActiveDrawer.None, forceRestoreToggleFocus: true);

    private void DocPreviewFitWidthClicked(object? sender, RoutedEventArgs e) =>
        SetDocumentPreviewFitModeInUi(PreviewZoomMode.FitWidth);

    private void DocPreviewFitPageClicked(object? sender, RoutedEventArgs e) =>
        SetDocumentPreviewFitModeInUi(PreviewZoomMode.FitPage);

    private void DocPreviewZoomOutClicked(object? sender, RoutedEventArgs e)
    {
        double current = _docPreviewComputedZoom;
        double next = PdfZoomSteps[0];
        for (int i = PdfZoomSteps.Length - 1; i >= 0; i--)
        {
            if (PdfZoomSteps[i] < current - 0.03)
            {
                next = PdfZoomSteps[i];
                break;
            }
        }
        SetDocumentPreviewZoomInUi(next);
    }

    private void DocPreviewZoomInClicked(object? sender, RoutedEventArgs e)
    {
        double current = _docPreviewComputedZoom;
        double next = PdfZoomSteps[^1];
        for (int i = 0; i < PdfZoomSteps.Length; i++)
        {
            if (PdfZoomSteps[i] > current + 0.03)
            {
                next = PdfZoomSteps[i];
                break;
            }
        }
        SetDocumentPreviewZoomInUi(next);
    }

    private void DocPreviewPdfTextToggleClicked(object? sender, RoutedEventArgs e)
    {
        _docPreviewShowExtractedPdfText = !_docPreviewShowExtractedPdfText;
        if (DocPreviewPdfPageTextViewer is not null)
            DocPreviewPdfPageTextViewer.IsVisible = _docPreviewShowExtractedPdfText;
    }

    private void DocPreviewRunCompareClicked(object? sender, RoutedEventArgs e) =>
        StartAction(async () => { _ = await CompareArtifactRevisionsInPreviewAsync(); });

    private void DocPreviewExportClicked(object? sender, RoutedEventArgs e) => StartAction(async () =>
    {
        if (_docPreviewModel is not { } model)
            return;

        string suggested = _docPreviewArtifact?.FileName ?? _docPreviewSource?.FileName ?? model.FileName;
        string ext = Path.GetExtension(suggested).TrimStart('.');
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export artifact revision",
            SuggestedFileName = suggested,
            DefaultExtension = string.IsNullOrEmpty(ext) ? "txt" : ext
        });
        if (file?.TryGetLocalPath() is not { Length: > 0 } localPath)
            return;

        try
        {
            var res = await ExportCurrentDocumentPreviewAsync(localPath, _docPreviewActiveRevision, allowOverwriteOriginal: false);
            ShowNotice($"Exported {Path.GetFileName(res.ExportedPath)}.");
        }
        catch (WorkspaceException ex)
        {
            ShowNotice(ex.Message, "doc_preview", "export_blocked");
        }
    });

    private void DocPreviewDocxParagraphPickerSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingDocPreviewPickers || _closing)
            return;

        if (DocPreviewDocxParagraphPicker?.SelectedItem is ComboBoxItem { Tag: int pIdx })
            SelectDocxParagraphInPreview(pIdx);
    }

    private void DocPreviewDocxSaveEditClicked(object? sender, RoutedEventArgs e) =>
        StartAction(async () => { _ = await SaveDocxParagraphEditInPreviewAsync(); });

    private void DocPreviewXlsxSheetPickerSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingDocPreviewPickers || _closing)
            return;

        if (DocPreviewXlsxSheetPicker?.SelectedItem is ComboBoxItem { Tag: int sIdx })
        {
            _docPreviewActiveXlsxSheetIndex = sIdx;
            RenderActiveXlsxSheet();
        }
    }

    private void DocPreviewXlsxApplyCellClicked(object? sender, RoutedEventArgs e) =>
        StartAction(async () => { _ = await SaveXlsxCellEditInPreviewAsync(); });

    private void DocPreviewPptxPrevClicked(object? sender, RoutedEventArgs e) =>
        SelectPptxSlideInPreview(Math.Max(1, _docPreviewActivePptxSlide - 1));

    private void DocPreviewPptxNextClicked(object? sender, RoutedEventArgs e) =>
        SelectPptxSlideInPreview(_docPreviewActivePptxSlide + 1);

    private void DocPreviewPptxSlidePickerSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingDocPreviewPickers || _closing)
            return;

        if (DocPreviewPptxSlidePicker?.SelectedItem is ComboBoxItem { Tag: int slideNum })
            SelectPptxSlideInPreview(slideNum);
    }

    private void DocPreviewPptxSaveSlideClicked(object? sender, RoutedEventArgs e) =>
        StartAction(async () => { _ = await SavePptxSlideEditInPreviewAsync(); });

    private void DocPreviewPdfPrevClicked(object? sender, RoutedEventArgs e) =>
        SelectPdfPageInPreview(Math.Max(1, _docPreviewActivePdfPage - 1));

    private void DocPreviewPdfNextClicked(object? sender, RoutedEventArgs e) =>
        SelectPdfPageInPreview(_docPreviewActivePdfPage + 1);

    private void DocPreviewPdfPagePickerSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingDocPreviewPickers || _closing)
            return;

        if (DocPreviewPdfPagePicker?.SelectedItem is ComboBoxItem { Tag: int pageNum })
            SelectPdfPageInPreview(pageNum);
    }

    private void DocPreviewPdfApplyEditClicked(object? sender, RoutedEventArgs e) =>
        StartAction(async () => { _ = await SavePdfTextEditInPreviewAsync(); });

    private void DocPreviewTextRenderedModeClicked(object? sender, RoutedEventArgs e) =>
        SetDocumentPreviewTextMode(sourceMode: false);

    private void DocPreviewTextSourceModeClicked(object? sender, RoutedEventArgs e) =>
        SetDocumentPreviewTextMode(sourceMode: true);

    private void DocPreviewTextSaveClicked(object? sender, RoutedEventArgs e) =>
        StartAction(async () => { _ = await SaveTextEditInPreviewAsync(); });

    private void DocPreviewAddAnnotationClicked(object? sender, RoutedEventArgs e) =>
        StartAction(async () => { _ = await AddArtifactAnnotationInPreviewAsync(); });

    private void DocPreviewAskModelSendClicked(object? sender, RoutedEventArgs e) =>
        StartAction(async () => { _ = await SendTargetedAskModelRevisionFromPreviewAsync(); });
}
