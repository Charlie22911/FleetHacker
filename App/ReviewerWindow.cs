using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace MediaReviewer
{
    sealed partial class ReviewerWindow : IDisposable
    {
        static readonly string[] BucketNames =
        {
            "To be reviewed",
            "Compliant",
            "Non-compliant",
            "Evidence",
            "AI suggestions",
            "Steganography"
        };
        static readonly string[] BucketIcons =
        {
            "📥  ",
            "🌿  ",
            "🚩  ",
            "🔒  ",
            "◇  ",
            "🔎  "
        };
        static readonly string[] BucketKeys =
        {
            "TO_REVIEW",
            "COMPLIANT",
            "NON_COMPLIANT",
            "EVIDENCE",
            DraftReview.Bucket,
            StegoFindings.Bucket
        };
        readonly ObservableCollection<CardItem> cards = new ObservableCollection<CardItem>();
        readonly Dictionary<string, Action<UiResult>> pending = new Dictionary<string, Action<UiResult>>();
        readonly HashSet<Window> databaseWindows = new HashSet<Window>();
        readonly GallerySelection selection;
        readonly MediaLoader loader = new MediaLoader();
        readonly DispatcherTimer timer;
        readonly ViewGeneration view = new ViewGeneration();
        readonly ViewGeneration inspection = new ViewGeneration();
        readonly ReviewPreferences options = new ReviewPreferences();
        readonly List<UndoEntry> undoStack = new List<UndoEntry>();
        sealed class UndoEntry
        {
            internal ReviewUndoItem[] Items;
            internal string OperationId;
            internal long Cost;
        }

        bool undoInFlight;
        bool uiFailureClosing;
        DispatcherTimer failureCloseTimer;
        ReviewerEngine engine, closingDatabase;
        StatusSnapshot status;
        string pageRequest, task, draftTask, preferencesSignature;
        ReviewPreferences savedPreferences;
        bool closing, allowClose, refresh, loadedPreferences, waitingOnClosePreference, switchingCatalog;
        long pageCommitVersion;
        long selectionRevision;
        bool advancingSelection;
        bool pageNumberEdited, settingPageNumber;
        bool restoringBucket;
        ReviewContinuation reviewContinuation;
        sealed class ReviewContinuation
        {
            internal long Generation, SelectionRevision, NextId;
            internal int Position;
        }

        string pageSearch = "", pageFolder = "";
        DateTime? databaseClosedAt;
        string gemmaCriteria = "", gemmaCustomCriteria = "";
        int gemmaSide = 256;
        int bucket, page = 1, pageCount = 1, marqoThreshold = DraftReview.DefaultMarqoThreshold, gemmaThreshold = DraftReview.DefaultGemmaThreshold, gemmaCustomThreshold = DraftReview.DefaultGemmaThreshold;
        bool gemmaAvailable, useGemma, gemmaCpuOnly, gemmaSettingsLoaded;
        long revision = -1;
        Window inspector;
        Action<MediaLoadResult> showInspection;
        internal Window Window { get; private set; }

        internal bool HasRenderedPreview
        {
            get
            {
                return cards.Any(c => c.Image != null) && mainControls.PreviewPane.ActualWidth > 0;
            }
        }

        static void Text(TextBlock label, string value)
        {
            label.Text = value ?? "";
        }

        void Message(string value)
        {
            Text(mainControls.MessageText, value);
        }

        bool Ready
        {
            get
            {
                return engine != null && engine.Ready && !engine.Faulted && !closing && !switchingCatalog;
            }
        }

        static string Id()
        {
            return Guid.NewGuid().ToString("N");
        }

        void InvalidateThumbnails()
        {
            foreach (var card in cards)
                card.ImageQueued = false;
            view.Advance();
        }

        internal bool HandleUiFailure(Exception error)
        {
            FailureDiagnostics.Record("Desktop callback", error);
            if (error is PresentationFailureException && !uiFailureClosing)
            {
                Message(error.Message);
                return true;
            }

            if (uiFailureClosing)
                return false;
            uiFailureClosing = true;
            // Gate writes before touching more presentation state; this path never saves preferences.
            if (engine != null)
                engine.FailStop(error);
            if (closingDatabase != null)
                closingDatabase.FailStop(error);
            timer.Stop();
            Window.IsEnabled = false;
            pending.Clear();
            loader.CloseAsync();
            paneLoader.CloseAsync();
            galleryAnimationTimer.Stop();
            galleryAnimations.CloseAsync();
            StopStegoPackage();
            Message("Review stopped safely. Close and reopen the database before continuing. Committed work is retained; inspect any unconfirmed output before retrying.");
            failureCloseTimer = new DispatcherTimer(DispatcherPriority.Background, Window.Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(100)
            };
            failureCloseTimer.Tick += (s, e) =>
            {
                if (engine != null && !engine.Closed || closingDatabase != null && !closingDatabase.Closed || !loader.Closed || !paneLoader.Closed || !galleryAnimations.Closed)
                    return;
                failureCloseTimer.Stop();
                allowClose = true;
                Window.Close();
            };
            failureCloseTimer.Start();
            if (Window.IsVisible)
                MessageBox.Show(Window, "Review stopped because an unexpected error left the current screen uncertain. The database is closing. Reopen it before continuing, and inspect any unconfirmed output before retrying.", "Review stopped safely", MessageBoxButton.OK, MessageBoxImage.Error);
            return true;
        }

        void TickSafely()
        {
            RunUiUpdate(Tick);
        }

        internal void RunUiUpdate(Action update)
        {
            try
            {
                update();
            }
            catch (Exception error)
            {
                if (!HandleUiFailure(error))
                    throw;
            }
        }

        internal ReviewerWindow(Window window, bool persistWorkspace = true)
        {
            Window = window;
            mainControls = new MainWindowControls(window);
            SetUpGalleryAnimations();
            var list = mainControls.CardList;
            list.ItemsSource = cards;
            list.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(CardClick));
            selection = new GallerySelection(mainControls.GalleryScroll, list, cards);
            selection.Changed += (s, e) => UpdateControls();
            timer = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(100)
            };
            timer.Tick += (s, e) => TickSafely();
            timer.Start();
            window.Closing += Closing;
            BindScanControls();
            BindPageControls();
            BindReviewControls();
            BindMaintenanceControls();
            SetUpWorkspace(persistWorkspace);
            SetUpCommandSections();
            UpdateControls();
        }

        void Click(Button button, Action action)
        {
            button.Click += (s, e) => Guard(action);
        }

        void SetUpCommandSections()
        {
            Action summarize = () =>
            {
                string mode = (string)((ComboBoxItem)mainControls.ModeBox.SelectedItem).Content;
                int workers = Number(mainControls.WorkerBox);
                string age = mainControls.AgeBox.Text.Trim();
                mainControls.ScanSettingsExpander.Header = "Scan settings · " + mode + " · " + workers + " workers" + (age == "0" ? "" : " · age limit");
                mainControls.ScanCogButton.Content = "⚙ " + mode + " · " + workers + "w" + (age == "0" ? "" : " · ≤" + age + "y");
                var type = mainControls.TypeBox.SelectedItem as ComboBoxItem;
                var smart = mainControls.SmartFilterBox.SelectedItem as ComboBoxItem;
                var sort = mainControls.SortBox.SelectedItem as ComboBoxItem;
                mainControls.FiltersExpander.Header = "Filters and display · " + (type == null ? "All types" : type.Content) + (smart != null && !String.IsNullOrEmpty((string)smart.Tag) ? " · " + smart.Content : "") + " · " + (sort == null ? "First found" : sort.Content) + (String.IsNullOrWhiteSpace(mainControls.FolderBox.Text) ? "" : " · folder filter");
                mainControls.ReviewNotesExpander.Header = "Reviewer and notes · " + (String.IsNullOrWhiteSpace(mainControls.ReviewerBox.Text) ? "No reviewer label" : mainControls.ReviewerBox.Text) + (String.IsNullOrWhiteSpace(mainControls.NotesBox.Text) ? "" : " · notes entered");
            };
            foreach (var choice in mainControls.SummaryChoices)
                choice.SelectionChanged += (s, e) => summarize();
            foreach (var input in mainControls.SummaryInputs)
                input.TextChanged += (s, e) => summarize();
            mainControls.FolderBox.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    e.Handled = true;
                    NewPage(1);
                }
            };
            // Keep a useful gallery area even with several sections open on a short screen.
            Window.SizeChanged += (s, e) => mainControls.TopControls.MaxHeight = Math.Max(220, Math.Min(400, Window.ActualHeight * 0.44));
            summarize();
        }

        void Guard(Action action)
        {
            try
            {
                action();
            }
            catch (Exception e)
            {
                bool expected = !(e is DatabaseException) && !(e is UncertainDatabaseStateException) && (e is IOException || e is ArgumentException || e is OperationCanceledException || e is ProtectedDetailsException || e.GetType() == typeof(InvalidOperationException));
                if (expected)
                    Message(FailureDiagnostics.Brief(e));
                else if (!HandleUiFailure(e))
                    throw;
            }
        }

        void Queue(string id, Action<UiResult> action)
        {
            pending.Add(id, action);
        }

        void Work(string id, string label, Action<UiResult> complete = null, bool notifyOnFailure = false)
        {
            task = id;
            Message(label + " queued…");
            Queue(id, r =>
            {
                if (task == id)
                    task = null;
                Message(r.Success ? (r.Value ?? (r.Reconnection == null ? label + " complete." : r.Reconnection.Summary)) : label + " failed: " + r.Error);
                if (complete != null && (r.Success || notifyOnFailure))
                    complete(r);
            });
        }

        void LoadPreferences()
        {
            mainControls.RetryPreferencesButton.Visibility = Visibility.Hidden;
            Queue(engine.RequestPreferences(), r =>
            {
                if (!r.Success)
                {
                    Text(mainControls.PreferencesText, "Preferences unavailable: " + r.Error);
                    mainControls.RetryPreferencesButton.Visibility = Visibility.Visible;
                    return;
                }

                savedPreferences = r.Preferences;
                preferencesSignature = r.Preferences.Signature;
                mainControls.PageSizeBox.SelectedItem = r.Preferences.PageSize;
                mainControls.WorkerBox.SelectedItem = r.Preferences.WorkerCount;
                mainControls.FitBox.SelectedIndex = r.Preferences.Fit == "UniformToFill" ? 1 : 0;
                mainControls.ModeBox.SelectedIndex = Array.IndexOf(new[] { "Quick", "Deep", "Custom" }, r.Preferences.Mode);
                mainControls.ReviewerBox.Text = String.IsNullOrEmpty(r.Preferences.Reviewer) ? WindowsReviewerLabel() : r.Preferences.Reviewer;
                mainControls.AgeBox.Text = r.Preferences.ModifiedAgeYears.ToString(CultureInfo.InvariantCulture);
                options.Families = r.Preferences.Families;
                options.IncludeApplicationData = r.Preferences.IncludeApplicationData;
                options.IncludeRootFiles = r.Preferences.IncludeRootFiles;
                options.ScanArchives = r.Preferences.ScanArchives;
                options.SniffRenamed = r.Preferences.SniffRenamed;
                options.DefaultSourceRoot = r.Preferences.DefaultSourceRoot;
                if (String.IsNullOrWhiteSpace(mainControls.SourceBox.Text))
                    mainControls.SourceBox.Text = options.DefaultSourceRoot;
                Text(mainControls.PreferencesText, String.IsNullOrEmpty(r.Preferences.Warning) ? "Preferences loaded for this database." : r.Preferences.Warning);
            });
        }

        string SavePreferences(ReviewerEngine target)
        {
            if (savedPreferences == null || savedPreferences.ReadOnly || !target.Ready || target.Faulted)
                return null;
            options.PageSize = Number(mainControls.PageSizeBox);
            options.WorkerCount = Number(mainControls.WorkerBox);
            options.ModifiedAgeYears = Age();
            options.Fit = Tag(mainControls.FitBox);
            options.Mode = Mode();
            options.Reviewer = mainControls.ReviewerBox.Text;
            return options.Signature == preferencesSignature ? null : target.RequestSavePreferences(options, Id());
        }

        static int Number(ComboBox choices)
        {
            return (int)choices.SelectedItem;
        }

        static string Tag(ComboBox choices)
        {
            return (string)((ComboBoxItem)choices.SelectedItem).Tag;
        }

        string Mode()
        {
            return (string)((ComboBoxItem)mainControls.ModeBox.SelectedItem).Content;
        }

        int Age()
        {
            int age;
            if (!Int32.TryParse(mainControls.AgeBox.Text, out age) || age < 0 || age > ScanOptions.MaxModifiedAgeYears)
                throw new ArgumentException("Enter an age from 0 to " + ScanOptions.MaxModifiedAgeYears + " years.");
            return age;
        }

        void StartScan()
        {
            string mode = Mode();
            var request = new ScanOptions
            {
                RootPath = mainControls.SourceBox.Text.Trim(),
                WorkerCount = Number(mainControls.WorkerBox),
                ModifiedAgeYears = Age(),
                ExcludeApplicationData = mode != "Deep" && !options.IncludeApplicationData,
                IncludeRootFiles = options.IncludeRootFiles,
                ScanArchives = options.ScanArchives,
                SniffRenamed = options.SniffRenamed,
                FingerprintPolicy = FingerprintPolicy.Full(),
                Extensions = mode == "Quick" ? Formats.Quick : mode == "Deep" ? Formats.Deep : options.Families.SelectMany(Formats.Filter).ToArray()
            };
            engine.StartScan(request);
            Message("Scan queued…");
        }

        void Tick()
        {
            if (closing)
            {
                ShutdownTick();
                return;
            }

            TickStegoPackage();
            if (engine == null)
                return;
            if (bucket == 3 && !engine.VaultUnlocked)
            {
                if (protectedWindow != null)
                    protectedWindow.Close();
                mainControls.ViewBox.SelectedIndex = 0;
            }

            status = engine.Status;
            Text(mainControls.ActivityText, status.RunningScan ? String.Format("{0} · user {1}/{2} · {3:N0}/{4:N0} file jobs finished · {5:N0} read/listing failures · {8:N0} preview failures · {6:N0} queued · WAL {7:N1} MiB", status.Stage, status.CompletedUsers, status.TotalUsers, status.ProcessedFiles, status.DiscoveredFiles, status.ReadFailures + status.ListingFailures, status.QueueCount, status.WalBytes / 1048576.0, status.PreviewFailures) : status.Stage);
            if (engine.Faulted && engine.DetectedHtml && pending.Count == 0)
            {
                OfferImport();
                return;
            }

            if (engine.Faulted && !String.IsNullOrEmpty(status.Error))
                Message(status.Error);
            UiResult result;
            for (int i = 0; i < 8 && engine.TryTakeResult(out result); i++)
                DispatchResult(result);
            if (Ready && !loadedPreferences)
            {
                loadedPreferences = true;
                Guard(LoadPreferences);
            }

            if (Ready && pageRequest == null && (refresh || status.Revision > revision) && !selection.Dragging)
                Guard(ReadPage);
            for (int i = 0; i < 12; i++)
            {
                MediaLoadResult media;
                if (!loader.TryTakeResult(out media))
                    break;
                if (media.Kind == "Inspect")
                {
                    if (inspection.Accept(media.Generation))
                    {
                        if (showInspection != null)
                            showInspection(media);
                        else
                            ApplyQuickPreview(media);
                    }

                    continue;
                }

                if (!view.Accept(media.Generation))
                    continue;
                CardItem card = cards.FirstOrDefault(c => c.Record.GroupId == media.GroupId && c.Record.ContentId == media.ContentId && c.Record.PreviewRevision == media.PreviewRevision);
                if (card != null)
                {
                    try
                    {
                        card.SetImage(media.Image, media.Error);
                    }
                    catch (FileFormatException error)
                    {
                        card.SetImage(null, "Preview could not be displayed");
                        throw new PresentationFailureException(error);
                    }

                    if (media.Image != null)
                        card.Record.PreviewBytes = null;
                }
            }

            DrainPanePreview();
            var focus = FocusedCard();
            IEnumerable<CardItem> toDecode = display == ReviewView.Thumbnails ? (IEnumerable<CardItem>)cards : focus == null ? new CardItem[0] : new[]
            {
                focus
            };
            foreach (CardItem card in toDecode)
                if (card.CanLoadImage)
                {
                    if (!loader.QueueThumbnail(card.Record.GroupId, card.Record.ContentId, view.Current, card.Record.PreviewBytes, card.Record.PreviewRevision))
                        break;
                    card.ImageQueued = true;
                }

            if (Ready)
            {
                if (gemmaSettingsLoaded)
                    engine.ConfigureGemma(gemmaAvailable, gemmaCpuOnly, gemmaCriteria, gemmaSide);
                Guard(LoadQuickPreview);
                Guard(LoadPanePreview);
            }

            string activeOperation = stegoTask ?? draftTask ?? task;
            var progress = activeOperation == null ? null : engine.GetOperationProgress(activeOperation);
            if (progress != null)
            {
                Text(mainControls.ActivityText, progress.Stage);
                if (draftTask != null && progress.State == "running" && (mainControls.MessageText.Text == "Gemma draft check queued…" || mainControls.MessageText.Text == "Marqo draft check queued…"))
                    Message("AI draft check running. Completed checks are saved.");
            }

            var bar = mainControls.ActivityProgress;
            if (status.RunningScan)
            {
                bar.Visibility = Visibility.Visible;
                if (status.DiscoveredFiles > 0)
                {
                    bar.IsIndeterminate = false;
                    bar.Value = Math.Min(100.0, 100.0 * status.ProcessedFiles / status.DiscoveredFiles);
                }
                else
                    bar.IsIndeterminate = true;
            }
            else if (progress != null)
            {
                bar.Visibility = Visibility.Visible;
                if (progress.Total.HasValue && progress.Total.Value > 0)
                {
                    bar.IsIndeterminate = false;
                    bar.Value = Math.Min(100.0, 100.0 * progress.Completed / progress.Total.Value);
                }
                else
                    bar.IsIndeterminate = true;
            }
            else
            {
                bar.Visibility = Visibility.Collapsed;
                bar.IsIndeterminate = false;
                bar.Value = 0;
            }

            UpdateControls();
        }

        void DispatchResult(UiResult result)
        {
            Action<UiResult> action;
            try
            {
                if (pending.TryGetValue(result.RequestId, out action))
                {
                    pending.Remove(result.RequestId);
                    action(result);
                }
                else if (result.Kind == "VideoSource")
                    PlaybackProxy.Release(result.Value);
            }
            catch (Exception e)
            {
                if (!HandleUiFailure(e))
                    throw;
            }
            finally
            {
                if (result.Evidence != null)
                    result.Evidence.Dispose();
            }
        }

        void UpdateControls()
        {
            bool ready = Ready, scanning = status != null && status.RunningScan;
            int count = Selected().Length;
            Text(mainControls.SelectionLabel, count + " selected");
            mainControls.CatalogButton.IsEnabled = !closing && !switchingCatalog && closingDatabase == null && !scanning && task == null && pending.Count == 0 && (engine == null || engine.Ready || engine.Faulted);
            bool drafting = ready && (engine.DraftReviewActive || engine.StegoAnalysisActive);
            mainControls.StartButton.IsEnabled = ready && !scanning && !drafting;
            mainControls.ResumeButton.IsEnabled = ready && !scanning && !drafting && status != null && !String.IsNullOrEmpty(status.ResumeId);
            mainControls.CancelButton.IsEnabled = ready && scanning;
            mainControls.AiDraftButton.IsEnabled = ready && revision >= 0;
            foreach (var button in mainControls.DatabaseActions)
                button.IsEnabled = ready;
            mainControls.PreviousButton.IsEnabled = ready && page > 1;
            mainControls.NextButton.IsEnabled = ready && page < pageCount;
            mainControls.ViewBox.IsEnabled = ready;
            foreach (var button in mainControls.SelectionActions)
                button.IsEnabled = ready && count > 0;
            foreach (var button in mainControls.SingleItemActions)
                button.IsEnabled = ready && count == 1;
            if (count == 1 && Selected().Single().Record.HistoricalEvidence)
                mainControls.ExportOriginalButton.IsEnabled = false;
            mainControls.SelectPageButton.IsEnabled = ready && display != ReviewView.Quick && cards.Any(c => c.CanSelect);
            mainControls.ClearSelectionButton.IsEnabled = ready && display != ReviewView.Quick && count > 0;
            bool canUndo = ready && !undoInFlight && undoStack.Count > 0 && task == null;
            mainControls.UndoReviewButton.IsEnabled = mainControls.QuickUndoButton.IsEnabled = canUndo;
            string undoTip = canUndo ? "Undo last review (" + undoStack[undoStack.Count - 1].Items.Length + " item" + (undoStack[undoStack.Count - 1].Items.Length == 1 ? "" : "s") + ") (Ctrl+Z)" : "Undo the last review decision in this session (Ctrl+Z)";
            mainControls.UndoReviewButton.ToolTip = mainControls.QuickUndoButton.ToolTip = undoTip;
            mainControls.CancelWorkButton.Visibility = ready && (stegoTask != null || task != null || draftTask != null) ? Visibility.Visible : Visibility.Collapsed;
            mainControls.VaultButton.Content = ready && engine.VaultUnlocked ? "🔒 Lock Supervisor access" : "🔑 Unlock Supervisor access";
            UpdateWorkspace();
            UpdateStegoControls();
        }

    }
}
