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
                return cards.Any(c => c.Image != null) && Get<FrameworkElement>("PreviewPane").ActualWidth > 0;
            }
        }

        T Get<T>(string name)
            where T : class
        {
            return (T)Window.FindName(name);
        }

        Button Button(string name)
        {
            return Get<Button>(name);
        }

        ComboBox Combo(string name)
        {
            return Get<ComboBox>(name);
        }

        TextBox Box(string name)
        {
            return Get<TextBox>(name);
        }

        void Text(string name, string value)
        {
            Get<TextBlock>(name).Text = value ?? "";
        }

        void Message(string value)
        {
            Text("MessageText", value);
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
            try
            {
                Tick();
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
            SetUpGalleryAnimations();
            var list = Get<ItemsControl>("CardList");
            list.ItemsSource = cards;
            list.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(CardClick));
            selection = new GallerySelection(Get<ScrollViewer>("GalleryScroll"), list, cards);
            selection.Changed += (s, e) => UpdateControls();
            timer = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(100)
            };
            timer.Tick += (s, e) => TickSafely();
            timer.Start();
            window.Closing += Closing;
            Click("CatalogButton", ChooseDatabase);
            Click("BrowseButton", () =>
            {
                string selected = ChooseFolder("Choose a media source", Box("SourceBox").Text);
                if (selected != null)
                    Box("SourceBox").Text = selected;
            });
            Click("StartButton", StartScan);
            Click("ResumeButton", () => engine.ResumeScan(status.ResumeId, Number("WorkerBox")));
            Click("CancelButton", () => engine.CancelScan());
            Click("AiDraftButton", ShowDraftReview);
            Click("FormatsButton", ChooseFormats);
            Click("OptionsButton", ChooseOptions);
            foreach (FormatFamily family in Formats.Families)
                Combo("TypeBox").Items.Add(new ComboBoxItem { Content = family.Label, Tag = family.Key });
            Combo("ViewBox").SelectionChanged += (s, e) =>
            {
                if (restoringBucket || Combo("ViewBox").SelectedIndex < 0)
                    return;
                int requested = Combo("ViewBox").SelectedIndex;
                if (requested == 3 && Ready && !engine.VaultUnlocked)
                {
                    restoringBucket = true;
                    try
                    {
                        Combo("ViewBox").SelectedIndex = bucket;
                    }
                    finally
                    {
                        restoringBucket = false;
                    }

                    Guard(() => Unlock(() =>
                    {
                        if (Ready)
                            Combo("ViewBox").SelectedIndex = 3;
                    }));
                    return;
                }

                bucket = requested;
                NewPage(1);
            };
            Click("FilterButton", () => NewPage(1));
            Click("ResetButton", ResetView);
            Click("PreviousButton", () => NewPage(page - 1));
            Click("NextButton", () => NewPage(page + 1));
            Click("GoButton", GoToPage);
            Box("PageBox").KeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    e.Handled = true;
                    Guard(GoToPage);
                }
            };
            Box("PageBox").TextChanged += (s, e) =>
            {
                if (!settingPageNumber)
                    pageNumberEdited = true;
            };
            Box("SearchBox").KeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    e.Handled = true;
                    NewPage(1);
                }
            };
            Combo("PageSizeBox").SelectionChanged += (s, e) => NewPage(1);
            Combo("SortBox").SelectionChanged += (s, e) =>
            {
                columnSort = null;
                NewPage(1);
            };
            Combo("TypeBox").SelectionChanged += (s, e) => NewPage(1);
            Combo("SmartFilterBox").SelectionChanged += (s, e) => NewPage(1);
            Combo("FitBox").SelectionChanged += (s, e) => SetFit();
            Click("SelectPageButton", () => SelectAll(true));
            Click("ClearSelectionButton", () => SelectAll(false));
            Click("CompliantButton", () => ReviewWorkspaceItems("COMPLIANT"));
            Click("UnreviewedButton", () => ReviewWorkspaceItems("TO_REVIEW"));
            Click("NonCompliantButton", () => ReviewWorkspaceItems("NON_COMPLIANT"));
            Click("CaptureEvidenceButton", () => ReviewWorkspaceItems("EVIDENCE"));
            Click("UndoReviewButton", UndoLastReview);
            foreach (string tagBtn in new[]
            {
                "NoteTagPersonalButton",
                "NoteTagUnauthorizedButton",
                "NoteTagRenamedButton",
                "NoteTagGameButton",
                "NoteTagFollowUpButton"
            }

            )
            {
                string btnName = tagBtn;
                Click(btnName, () => AppendNoteTag(Box("NotesBox"), (string)Button(btnName).Tag));
            }

            Click("ClearNotesButton", () => Box("NotesBox").Clear());
            Click("RetryPreviewsButton", () => Work(engine.RequestPreviewRetry(Selected().Select(c => c.Record.GroupId).ToArray()), "Preview retry"));
            Click("VaultButton", () =>
            {
                if (engine.VaultUnlocked)
                {
                    if (protectedWindow != null)
                        protectedWindow.Close();
                    Work(engine.RequestVaultLock(), "Lock Supervisor access");
                }
                else
                    Unlock(null);
            });
            Click("StoredOriginalButton", () => Original(Selected().Single().Record));
            Click("ExportOriginalButton", () => ExportOriginal(Selected().Single().Record));
            Click("RetainOriginalsButton", RetainOriginals);
            Click("MaintenanceButton", Maintenance);
            Click("PreviewTasksButton", PreviewTasks);
            Click("VerifyButton", () => Verify(Selected().Single().Record));
            Click("IdentityHistoryButton", () => Work(engine.RequestIdentityHistory(Selected().Single().Record.GroupId), "Identity history", r => ShowText("Identity history", r.Value)));
            Click("LogButton", () => Queue(engine.RequestLog(), r =>
            {
                if (r.Success)
                    ShowText("Log", r.Value);
                else
                    Message(r.Error);
            }));
            Click("CancelWorkButton", () =>
            {
                string active = stegoTask ?? draftTask ?? task;
                if (active != null)
                    engine.CancelOperation(active);
            });
            Click("RetryPreferencesButton", LoadPreferences);
            Click("ShutdownRetryButton", SaveBeforeClose);
            Click("ShutdownKeepSavedButton", () =>
            {
                waitingOnClosePreference = false;
                engine.CloseAsync();
            });
            Click("HelpButton", () => ShowText("Help", "Create or open a database on a local drive. Choose a local folder, mapped drive or UNC media source. The sidebar holds the review queues, view modes and database tools. Use the arrows at the panel edges to collapse or reopen them. Drag the thin preview divider immediately to the left of its arrow to resize it.\n\nDouble-click an item to open Inspect without changing the view. Choose Quick Review in the sidebar for directional review. Swipe or drag left for the previous item, right for the next item, up for Compliant, or down for Non-compliant. The arrow keys do the same when the image is focused. Use Details / notes or Inspect for a closer look.\n\nQuick scans common images and video. Deep also includes RAW and AppData. Use Resume scan after a cancellation.\n\nNew databases encrypt saved previews, notes and review data. Use the database password to open the workspace. The separate Supervisor password unlocks retained originals, including Evidence. Earlier unencrypted databases remain readable; use Save encrypted database copy to protect a new copy. Keep passwords safe: there is no password recovery. Original media in source folders and deliberately exported files keep their own protection."));
            Click("AboutButton", About);
            SetUpWorkspace(persistWorkspace);
            SetUpCommandSections();
            UpdateControls();
        }

        void Click(string name, Action action)
        {
            Button(name).Click += (s, e) => Guard(action);
        }

        void SetUpCommandSections()
        {
            Action summarize = () =>
            {
                string mode = (string)((ComboBoxItem)Combo("ModeBox").SelectedItem).Content;
                int workers = Number("WorkerBox");
                string age = Box("AgeBox").Text.Trim();
                Get<Expander>("ScanSettingsExpander").Header = "Scan settings · " + mode + " · " + workers + " workers" + (age == "0" ? "" : " · age limit");
                Button("ScanCogButton").Content = "⚙ " + mode + " · " + workers + "w" + (age == "0" ? "" : " · ≤" + age + "y");
                var type = Combo("TypeBox").SelectedItem as ComboBoxItem;
                var smart = Combo("SmartFilterBox").SelectedItem as ComboBoxItem;
                var sort = Combo("SortBox").SelectedItem as ComboBoxItem;
                Get<Expander>("FiltersExpander").Header = "Filters and display · " + (type == null ? "All types" : type.Content) + (smart != null && !String.IsNullOrEmpty((string)smart.Tag) ? " · " + smart.Content : "") + " · " + (sort == null ? "First found" : sort.Content) + (String.IsNullOrWhiteSpace(Box("FolderBox").Text) ? "" : " · folder filter");
                Get<Expander>("ReviewNotesExpander").Header = "Reviewer and notes · " + (String.IsNullOrWhiteSpace(Box("ReviewerBox").Text) ? "No reviewer label" : Box("ReviewerBox").Text) + (String.IsNullOrWhiteSpace(Box("NotesBox").Text) ? "" : " · notes entered");
            };
            foreach (string name in new[]
            {
                "ModeBox",
                "WorkerBox",
                "TypeBox",
                "SmartFilterBox",
                "SortBox"
            }

            )
                Combo(name).SelectionChanged += (s, e) => summarize();
            foreach (string name in new[]
            {
                "AgeBox",
                "FolderBox",
                "ReviewerBox",
                "NotesBox"
            }

            )
                Box(name).TextChanged += (s, e) => summarize();
            Box("FolderBox").KeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    e.Handled = true;
                    NewPage(1);
                }
            };
            // Keep a useful gallery area even with several sections open on a short screen.
            Window.SizeChanged += (s, e) => Get<FrameworkElement>("TopControls").MaxHeight = Math.Max(220, Math.Min(400, Window.ActualHeight * 0.44));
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

        void ChooseDatabase()
        {
            var picker = new OpenFileDialog
            {
                Title = "Select an existing database or enter a new filename",
                Filter = "Databases and Evidence packages (*.sqlite;*.db;*.mcrevidence)|*.sqlite;*.db;*.mcrevidence|All files (*.*)|*.*",
                CheckFileExists = false,
                CheckPathExists = true,
                DefaultExt = ".sqlite"
            };
            if (picker.ShowDialog(Window) != true)
                return;
            string path = picker.FileName;
            if (String.Equals(Path.GetExtension(path), ".mcrevidence", StringComparison.OrdinalIgnoreCase))
                OpenPackage(path);
            else
                Open(path, IsNewCatalogPath(path));
        }

        internal static bool IsNewCatalogPath(string path)
        {
            try
            {
                if ((File.GetAttributes(Paths.Io(path)) & FileAttributes.Directory) != 0)
                    throw new ArgumentException("Select a database file or enter a new filename.");
                return false;
            }
            catch (FileNotFoundException)
            {
                return true;
            }
        }

        internal void Open(string path, bool create)
        {
            if (closing || closingDatabase != null || engine != null && ((!Ready && !engine.Faulted) || status != null && status.RunningScan || pending.Count != 0 || task != null))
                throw new InvalidOperationException("Wait for current work to finish before changing databases.");
            bool encrypted = !create && DatabaseProtection.IsEncrypted(path);
            DatabaseCredentials access = create ? SetupDatabasePasswords(true) : encrypted ? UnlockDatabase(path) : null;
            if ((create || encrypted) && access == null)
                return;
            OpenPrepared(path, create, access);
        }

        void OpenPrepared(string path, bool create, DatabaseCredentials access)
        {
            if (engine == null)
            {
                StartOpen(path, create, null, access);
                return;
            }

            var old = engine;
            string save = SavePreferences(old);
            if (save != null)
            {
                string signature = options.Signature;
                switchingCatalog = true;
                Message("Saving preferences before changing databases…");
                UpdateControls();
                Queue(save, r =>
                {
                    switchingCatalog = false;
                    if (r.Success)
                        preferencesSignature = signature;
                    if (closing)
                    {
                        if (access != null)
                            access.Dispose();
                        if (r.Success)
                            SaveBeforeClose();
                        else
                            PreferenceCloseFailed(r.Error);
                        return;
                    }

                    if (r.Success)
                        SwitchCatalog(old, path, create, access);
                    else
                    {
                        if (access != null)
                            access.Dispose();
                        Message("Could not save preferences. The current database is still open. " + r.Error);
                    }
                });
                return;
            }

            SwitchCatalog(old, path, create, access);
        }

        void SwitchCatalog(ReviewerEngine old, string path, bool create, DatabaseCredentials access)
        {
            if (inspector != null)
                inspector.Close();
            if (protectedWindow != null)
                protectedWindow.Close();
            CloseDatabaseWindows();
            closingDatabase = old;
            engine = null;
            UpdateControls();
            Text("ActivityText", "Closing the current database…");
            old.CloseAsync();
            var wait = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(100)
            };
            wait.Tick += (s, e) =>
            {
                if (old.Closed)
                {
                    wait.Stop();
                    closingDatabase = null;
                    if (!closing)
                        Guard(() => StartOpen(path, create, null, access));
                    else if (access != null)
                        access.Dispose();
                }
            };
            wait.Start();
        }

        void StartOpen(string path, bool create, string html, DatabaseCredentials access = null)
        {
            if (inspector != null)
                inspector.Close();
            if (protectedWindow != null)
                protectedWindow.Close();
            ClearCards();
            ClearWorkspaceNoteDrafts();
            pending.Clear();
            undoStack.Clear();
            view.Advance();
            page = 1;
            quickIndex = 0;
            bucket = 0;
            revision = -1;
            status = null;
            pageRequest = null;
            pageNumberEdited = false;
            SetPageNumber();
            Combo("ViewBox").SelectedIndex = 0;
            gemmaSide = 256;
            marqoThreshold = DraftReview.DefaultMarqoThreshold;
            gemmaThreshold = gemmaCustomThreshold = DraftReview.DefaultGemmaThreshold;
            gemmaCriteria = gemmaCustomCriteria = "";
            useGemma = false;
            gemmaCpuOnly = false;
            gemmaSettingsLoaded = false;
            gemmaAvailable = DraftModelWorker.GemmaAvailable();
            pageSearch = Box("SearchBox").Text;
            pageFolder = Box("FolderBox").Text;
            refresh = true;
            loadedPreferences = false;
            preferencesSignature = null;
            savedPreferences = null;
            offeredImport = false;
            options.DefaultSourceRoot = "";
            Box("SourceBox").Clear();
            engine = access != null ? html == null ? ReviewerEngine.OpenProtected(path, create, access) : ReviewerEngine.ImportHtmlProtected(html, path, access) : html == null ? ReviewerEngine.Open(path, create) : ReviewerEngine.ImportHtml(html, path);
            Text("DatabaseLabel", path + (engine.DatabaseEncrypted ? " · Encrypted" : " · Not encrypted"));
            Text("ActivityText", html != null ? "Importing HTML database…" : "Opening database…");
            Text("PreferencesText", "Loading saved preferences…");
            UpdateControls();
        }

        void LoadPreferences()
        {
            Button("RetryPreferencesButton").Visibility = Visibility.Hidden;
            Queue(engine.RequestPreferences(), r =>
            {
                if (!r.Success)
                {
                    Text("PreferencesText", "Preferences unavailable: " + r.Error);
                    Button("RetryPreferencesButton").Visibility = Visibility.Visible;
                    return;
                }

                savedPreferences = r.Preferences;
                preferencesSignature = r.Preferences.Signature;
                Combo("PageSizeBox").SelectedItem = r.Preferences.PageSize;
                Combo("WorkerBox").SelectedItem = r.Preferences.WorkerCount;
                Combo("FitBox").SelectedIndex = r.Preferences.Fit == "UniformToFill" ? 1 : 0;
                Combo("ModeBox").SelectedIndex = Array.IndexOf(new[] { "Quick", "Deep", "Custom" }, r.Preferences.Mode);
                Box("ReviewerBox").Text = String.IsNullOrEmpty(r.Preferences.Reviewer) ? WindowsReviewerLabel() : r.Preferences.Reviewer;
                Box("AgeBox").Text = r.Preferences.ModifiedAgeYears.ToString(CultureInfo.InvariantCulture);
                options.Families = r.Preferences.Families;
                options.IncludeApplicationData = r.Preferences.IncludeApplicationData;
                options.IncludeRootFiles = r.Preferences.IncludeRootFiles;
                options.ScanArchives = r.Preferences.ScanArchives;
                options.SniffRenamed = r.Preferences.SniffRenamed;
                options.DefaultSourceRoot = r.Preferences.DefaultSourceRoot;
                if (String.IsNullOrWhiteSpace(Box("SourceBox").Text))
                    Box("SourceBox").Text = options.DefaultSourceRoot;
                Text("PreferencesText", String.IsNullOrEmpty(r.Preferences.Warning) ? "Preferences loaded for this database." : r.Preferences.Warning);
            });
        }

        string SavePreferences(ReviewerEngine target)
        {
            if (savedPreferences == null || savedPreferences.ReadOnly || !target.Ready || target.Faulted)
                return null;
            options.PageSize = Number("PageSizeBox");
            options.WorkerCount = Number("WorkerBox");
            options.ModifiedAgeYears = Age();
            options.Fit = Tag("FitBox");
            options.Mode = Mode();
            options.Reviewer = Box("ReviewerBox").Text;
            return options.Signature == preferencesSignature ? null : target.RequestSavePreferences(options, Id());
        }

        int Number(string name)
        {
            return (int)Combo(name).SelectedItem;
        }

        string Tag(string name)
        {
            return (string)((ComboBoxItem)Combo(name).SelectedItem).Tag;
        }

        string Mode()
        {
            return (string)((ComboBoxItem)Combo("ModeBox").SelectedItem).Content;
        }

        int Age()
        {
            int age;
            if (!Int32.TryParse(Box("AgeBox").Text, out age) || age < 0 || age > ScanOptions.MaxModifiedAgeYears)
                throw new ArgumentException("Enter an age from 0 to " + ScanOptions.MaxModifiedAgeYears + " years.");
            return age;
        }

        void StartScan()
        {
            string mode = Mode();
            var request = new ScanOptions
            {
                RootPath = Box("SourceBox").Text.Trim(),
                WorkerCount = Number("WorkerBox"),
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

        void SelectAll(bool value)
        {
            foreach (CardItem card in cards)
                if (card.CanSelect)
                    card.IsSelected = value;
            UpdateControls();
        }

        CardItem[] Selected()
        {
            if (display == ReviewView.Quick)
            {
                var card = QuickCard();
                return card != null && card.CanSelect ? new[]
                {
                    card
                }

                : new CardItem[0];
            }

            return cards.Where(c => c.IsSelected && c.CanSelect).ToArray();
        }

        void SetFit()
        {
            var style = new Style(typeof(Image));
            style.Setters.Add(new Setter(Image.StretchProperty, Tag("FitBox") == "Uniform" ? Stretch.Uniform : Stretch.UniformToFill));
            style.Setters.Add(new Setter(Image.HorizontalAlignmentProperty, HorizontalAlignment.Center));
            style.Setters.Add(new Setter(Image.VerticalAlignmentProperty, VerticalAlignment.Center));
            Window.Resources["ThumbnailStyle"] = style;
        }

        void ResetView()
        {
            Box("SearchBox").Clear();
            Box("FolderBox").Clear();
            columnSort = null;
            Combo("TypeBox").SelectedIndex = 0;
            Combo("SmartFilterBox").SelectedIndex = 0;
            Combo("SortBox").SelectedIndex = 0;
            Combo("FitBox").SelectedIndex = 0;
            UpdateColumnHeaders();
            NewPage(1);
        }

        void GoToPage()
        {
            int requested;
            if (!Int32.TryParse(Box("PageBox").Text, out requested) || requested < 1 || requested > pageCount)
                throw new ArgumentException("Enter a page from 1 to " + pageCount + ".");
            NewPage(requested);
        }

        void NewPage(int target)
        {
            if (!Ready)
                return;
            pageSearch = Box("SearchBox").Text;
            pageFolder = Box("FolderBox").Text;
            page = Math.Max(1, target);
            quickIndex = 0;
            view.Advance();
            refresh = true;
            pageNumberEdited = false;
            SetPageNumber();
            ClearCards();
            Get<ScrollViewer>("GalleryScroll").ScrollToTop();
        }

        void ReadPage()
        {
            var request = new PageRequest
            {
                Generation = view.Current,
                Bucket = BucketKeys[bucket],
                Page = page,
                PageSize = Number("PageSizeBox"),
                Search = pageSearch,
                Folder = pageFolder,
                Type = Tag("TypeBox"),
                Filter = Tag("SmartFilterBox"),
                Sort = columnSort ?? Tag("SortBox"),
                SortDescending = columnSort == null ? (bool? )null : columnDescending,
                GemmaAvailable = gemmaAvailable,
                CachedPreviews = cards.Where(c => c.Image != null || c.Record.PreviewBytes != null).ToDictionary(c => c.Record.GroupId, c => new PreviewVersion(c.Record))
            };
            long commitVersion = pageCommitVersion;
            pageRequest = engine.RequestPage(request);
            refresh = false;
            Queue(pageRequest, r =>
            {
                pageRequest = null;
                if (!view.Accept(r.Generation) || commitVersion != pageCommitVersion)
                    return;
                if (r.Success)
                    ApplyPage(r.Page);
                else
                    Message(r.Error);
            });
        }

        internal void ApplyPage(PageData result)
        {
            revision = result.Revision;
            page = result.Page;
            pageCount = (int)Math.Max(1, Math.Min(Int32.MaxValue, (result.Total + result.PageSize - 1) / result.PageSize));
            if (!pageNumberEdited)
                SetPageNumber();
            Text("PageLabel", "Page " + page + " of " + pageCount + " · " + result.Total.ToString("N0") + " matching items");
            marqoThreshold = result.MarqoThreshold;
            gemmaThreshold = result.GemmaThreshold;
            useGemma = result.UseGemma;
            gemmaCpuOnly = result.GemmaCpuOnly;
            gemmaCriteria = result.GemmaCriteria;
            gemmaSide = result.GemmaSide;
            gemmaCustomCriteria = result.GemmaCustomCriteria;
            gemmaCustomThreshold = result.GemmaCustomThreshold;
            gemmaSettingsLoaded = true;
            Button("Queue4").ToolTip = "Suggestions from " + (useGemma ? "Gemma 4 E2B" : "Marqo") + ", highest score first by default.";
            for (int i = 0; i < BucketNames.Length; i++)
                Button("Queue" + i).Content = ((ComboBoxItem)Combo("ViewBox").Items[i]).Content = BucketIcons[i] + BucketNames[i] + " (" + (i == 4 ? result.AiTotal : i == 5 ? result.StegoTotal : result.Totals[i]).ToString("N0") + ")";
            var active = display == ReviewView.Quick ? QuickCard() : null;
            MediaRow activeRow = active == null ? null : active.Record;
            int previousPosition = active == null ? quickIndex : QuickPosition;
            var ids = new HashSet<long>(result.Rows.Select(row => row.GroupId));
            var remaining = cards.Where(card => ids.Contains(card.Record.GroupId)).ToDictionary(card => card.Record.GroupId);
            for (int i = cards.Count - 1; i >= 0; i--)
            {
                if (ids.Contains(cards[i].Record.GroupId))
                    continue;
                cards[i].PropertyChanged -= CardChanged;
                cards.RemoveAt(i);
            }

            int activePosition = -1;
            for (int i = 0; i < result.Rows.Count; i++)
            {
                MediaRow row = result.Rows[i];
                CardItem card;
                if (!remaining.TryGetValue(row.GroupId, out card))
                {
                    card = new CardItem(row);
                    card.PropertyChanged += CardChanged;
                    cards.Insert(i, card);
                }
                else
                {
                    card.Update(row);
                    if (!ReferenceEquals(cards[i], card))
                        cards.Move(cards.IndexOf(card), i);
                }

                if (activeRow != null && activeRow.GroupId == row.GroupId && activeRow.ContentId == row.ContentId)
                    activePosition = i;
            }

            // If the current item leaves the page, keep its slot or fall back to the last slot.
            quickIndex = activePosition >= 0 ? activePosition : Math.Min(previousPosition, Math.Max(0, cards.Count - 1));
            if (activeRow != null && (activePosition < 0 || !SamePreviewSource(activeRow, cards[activePosition].Record)))
            {
                CancelQuickGesture();
                ResetQuickPreview();
            }

            Get<Border>("EmptyPanel").Visibility = cards.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ContinueReviewSelection();
            bool filtered = !String.IsNullOrWhiteSpace(pageSearch) || !String.IsNullOrWhiteSpace(pageFolder) || !String.IsNullOrEmpty(Tag("TypeBox")) || !String.IsNullOrEmpty(Tag("SmartFilterBox"));
            Text("EmptyTitle", bucket == 3 && filtered ? "🔒 Evidence details require unlock" : "🎉 All clear in this view!");
            Text("EmptyText", bucket == 3 && filtered ? "Clear search and filters to browse Evidence items. Unlock a saved original to view its authenticated capture details." : "Nothing matches right now — try scanning a folder, switching spaces on the left, or clearing your filters.");
            if (bucket == 5 && cards.Count == 0)
            {
                Text("EmptyTitle", "No steganography findings to review");
                Text("EmptyText", "Run Hidden data scan to check photos for hidden data. Suspect photos appear here with scan details in their notes.");
            }

            if (bucket == 4 && cards.Count == 0)
            {
                Text("EmptyTitle", "No matching AI suggestions");
                Text("EmptyText", "Run an AI draft check on your database, adjust the threshold, or clear the active filters.");
            }
        }

        void ClearCards()
        {
            galleryAnimations.Clear();
            CancelQuickGesture();
            ResetQuickPreview();
            ResetPanePreview();
            foreach (var card in cards)
                card.PropertyChanged -= CardChanged;
            cards.Clear();
        }

        void SetPageNumber()
        {
            settingPageNumber = true;
            try
            {
                Box("PageBox").Text = page.ToString(CultureInfo.InvariantCulture);
            }
            finally
            {
                settingPageNumber = false;
            }
        }

        void Remove(CardItem card)
        {
            int index = cards.IndexOf(card);
            if (index < 0)
                return;
            if (display == ReviewView.Quick)
            {
                int current = QuickPosition;
                if (index == current)
                {
                    CancelQuickGesture();
                    ResetQuickPreview();
                }

                if (index < current)
                    quickIndex = current - 1;
            }

            card.PropertyChanged -= CardChanged;
            cards.RemoveAt(index);
        }

        void CardChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == "IsSelected" && !advancingSelection)
            {
                selectionRevision++;
                reviewContinuation = null;
            }

            if ((e.PropertyName == "IsSelected" || e.PropertyName == "CanSelect") && !selection.Updating)
                UpdateControls();
        }

        void ContinueReviewSelection()
        {
            var continuation = reviewContinuation;
            reviewContinuation = null;
            if (continuation == null || !view.Accept(continuation.Generation) || selectionRevision != continuation.SelectionRevision || display == ReviewView.Quick)
                return;
            var next = cards.FirstOrDefault(c => c.Record.GroupId == continuation.NextId && c.CanSelect) ?? cards.Skip(Math.Min(continuation.Position, Math.Max(0, cards.Count - 1))).FirstOrDefault(c => c.CanSelect);
            if (next == null)
                return;
            advancingSelection = true;
            try
            {
                foreach (var card in cards)
                    card.IsSelected = ReferenceEquals(card, next);
            }
            finally
            {
                advancingSelection = false;
            }

            if (display == ReviewView.List)
                Get<ListView>("ReviewList").ScrollIntoView(next);
            else
            {
                var tile = Get<ItemsControl>("CardList").ItemContainerGenerator.ContainerFromItem(next) as FrameworkElement;
                if (tile != null)
                    tile.BringIntoView();
            }
        }

        void CardClick(object sender, RoutedEventArgs e)
        {
            var button = e.OriginalSource as Button;
            var card = button == null ? null : button.DataContext as CardItem;
            if (card == null || !Ready)
                return;
            if (button.Name == "CardDetailsButton")
                Guard(() => Details(card.Record));
            if (button.Name == "CardInspectButton")
                Guard(() => Inspect(card.Record));
        }

        void Review(string destination, CardItem[] chosen, Action<UiResult> done = null, string reviewer = null, string notes = null, Func<bool> stillIntended = null)
        {
            if (chosen.Length == 0 || stillIntended != null && !stillIntended())
                return;
            bool protectedChange = destination == "NON_COMPLIANT" || destination == "EVIDENCE" || chosen.Any(c => c.Record.Status == "EVIDENCE");
            if (protectedChange && engine.DraftReviewActive)
                throw new InvalidOperationException("Finish or cancel the AI draft check before saving a review that uses protected originals.");
            if (protectedChange && !engine.VaultUnlocked)
            {
                var catalog = engine;
                long generationAtPrompt = view.Current;
                var originalRows = chosen.Select(c => c.Record).ToArray();
                string label = reviewer ?? Box("ReviewerBox").Text, draft = notes ?? Box("NotesBox").Text;
                foreach (var card in chosen)
                    card.IsPending = true;
                Action release = () =>
                {
                    foreach (var card in chosen)
                        card.IsPending = false;
                };
                Unlock(() =>
                {
                    release();
                    if (!Ready || catalog != engine || !view.Accept(generationAtPrompt) || stillIntended != null && !stillIntended() || chosen.Where((card, i) => !card.CanSelect || card.Record.ContentId != originalRows[i].ContentId || card.Record.ReviewRevision != originalRows[i].ReviewRevision).Any())
                    {
                        Message("The selection or saved review changed while unlocking. Select the item again.");
                        return;
                    }

                    Review(destination, chosen, done, label, draft, stillIntended);
                }, release);
                return;
            }

            var undoSnapshots = chosen.Select(c => new ReviewUndoItem { GroupId = c.Record.GroupId, PriorRevision = c.Record.ReviewRevision, Status = c.Record.Status ?? "TO_REVIEW", Reviewer = c.Record.Reviewer ?? "", Notes = c.Record.Notes ?? "" }).ToArray();
            var request = new ReviewRequest
            {
                Status = destination,
                OperationId = Id(),
                Reviewer = reviewer ?? Box("ReviewerBox").Text,
                Notes = notes ?? Box("NotesBox").Text,
                GroupIds = chosen.Select(c => c.Record.GroupId).ToArray(),
                ExpectedRevisions = chosen.ToDictionary(c => c.Record.GroupId, c => c.Record.ReviewRevision)
            };
            foreach (var snapshot in undoSnapshots)
                snapshot.ReviewOperationId = request.OperationId;
            bool fromEvidence = chosen.Any(c => c.Record.Status == "EVIDENCE");
            if (destination == "EVIDENCE" && fromEvidence)
                throw new InvalidOperationException("The selected item is already in Evidence.");
            if (fromEvidence && destination != "EVIDENCE" && MessageBox.Show(Window, "Move the selected items out of Evidence?", "Move Evidence", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;
            string id = fromEvidence ? engine.RequestEvidenceReclassify(request) : destination == "EVIDENCE" ? engine.RequestOriginalRetention(request) : engine.RequestReview(request);
            if (protectedChange)
                task = id;
            foreach (CardItem card in chosen)
                card.IsPending = true;
            long generation = view.Current;
            Queue(id, r =>
            {
                if (task == id)
                    task = null;
                if (r.Success)
                    pageCommitVersion++;
                advancingSelection = true;
                try
                {
                    foreach (CardItem card in chosen)
                    {
                        card.IsPending = false;
                        if (r.Success)
                        {
                            card.IsSelected = false;
                            if (view.Accept(generation) && destination != BucketKeys[bucket])
                                Remove(card);
                        }
                    }
                }
                finally
                {
                    advancingSelection = false;
                }

                Message(r.Success ? "Review saved." + (String.IsNullOrEmpty(r.Warning) ? "" : " " + r.Warning) : "Review failed. Selection retained. " + r.Error);
                if (destination == "EVIDENCE" && r.GroupIds != null)
                    foreach (var window in ordinaryDetails.Where(pair => r.GroupIds.Contains(pair.Value)).Select(pair => pair.Key).ToArray())
                        window.Close();
                if (r.Success)
                {
                    if (!fromEvidence && destination != "EVIDENCE")
                        RememberUndo(undoSnapshots, r.ReviewRevisions);
                    if (notes == null)
                        ForgetWorkspaceNoteDrafts(request.GroupIds);
                    refresh = true;
                }

                if (done != null)
                    done(r);
            });
            Message("Review pending…");
        }

        internal static void AppendNoteTag(TextBox box, string tag)
        {
            if (box == null || String.IsNullOrWhiteSpace(tag) || box.IsReadOnly)
                return;
            string current = (box.Text ?? "").Trim();
            var parts = current.Length == 0 ? new List<string>() : current.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
            if (parts.Any(p => String.Equals(p, tag, StringComparison.OrdinalIgnoreCase)))
                return;
            parts.Add(tag);
            string updated = String.Join("; ", parts);
            if (updated.Length <= box.MaxLength || box.MaxLength <= 0)
            {
                box.Text = updated;
                box.CaretIndex = box.Text.Length;
            }
        }

        void RememberUndo(ReviewUndoItem[] items, Dictionary<long, long> revisions)
        {
            long cost = 2048 + items.Sum(item => item.Cost);
            if (revisions == null || cost > ReviewerEngine.UndoQueueLimit || items.Any(item => !revisions.ContainsKey(item.GroupId) || item.Notes.Length > 16384 || item.Reviewer.Length > 128))
                return;
            foreach (var item in items)
                item.ExpectedRevision = revisions[item.GroupId];
            while (undoStack.Count >= 32 || undoStack.Sum(entry => entry.Cost) + cost > 4L * 1024 * 1024)
                undoStack.RemoveAt(0);
            undoStack.Add(new UndoEntry { Items = items, OperationId = Id(), Cost = cost });
        }

        void UndoLastReview()
        {
            if (!Ready || undoInFlight || task != null || undoStack.Count == 0)
                return;
            var entry = undoStack[undoStack.Count - 1];
            string request = engine.RequestUndoReview(entry.Items, entry.OperationId);
            undoInFlight = true;
            Message("Undo pending…");
            Queue(request, r =>
            {
                undoInFlight = false;
                if (r.Success)
                {
                    pageCommitVersion++;
                    int index = undoStack.IndexOf(entry);
                    // Carry the revision back only if Undo restored the state written by the earlier review.
                    if (r.ReviewRevisions != null)
                        foreach (var restored in entry.Items)
                        {
                            var predecessor = undoStack.Take(Math.Max(0, index)).Reverse().SelectMany(e => e.Items).FirstOrDefault(item => item.GroupId == restored.GroupId);
                            if (predecessor != null && predecessor.ExpectedRevision == restored.PriorRevision)
                                predecessor.ExpectedRevision = r.ReviewRevisions[restored.GroupId];
                        }

                    undoStack.Remove(entry);
                    refresh = true;
                }

                Message(r.Success ? "Review undone." : "Undo failed. " + r.Error);
                UpdateControls();
            });
            UpdateControls();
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
                Combo("ViewBox").SelectedIndex = 0;
            }

            status = engine.Status;
            Text("ActivityText", status.RunningScan ? String.Format("{0} · user {1}/{2} · {3:N0}/{4:N0} file jobs finished · {5:N0} read/listing failures · {8:N0} preview failures · {6:N0} queued · WAL {7:N1} MiB", status.Stage, status.CompletedUsers, status.TotalUsers, status.ProcessedFiles, status.DiscoveredFiles, status.ReadFailures + status.ListingFailures, status.QueueCount, status.WalBytes / 1048576.0, status.PreviewFailures) : status.Stage);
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
                Text("ActivityText", progress.Stage);
                if (draftTask != null && progress.State == "running" && (Get<TextBlock>("MessageText").Text == "Gemma draft check queued…" || Get<TextBlock>("MessageText").Text == "Marqo draft check queued…"))
                    Message("AI draft check running. Completed checks are saved.");
            }

            var bar = Get<ProgressBar>("ActivityProgress");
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
            Text("SelectionLabel", count + " selected");
            Button("CatalogButton").IsEnabled = !closing && !switchingCatalog && closingDatabase == null && !scanning && task == null && pending.Count == 0 && (engine == null || engine.Ready || engine.Faulted);
            bool drafting = ready && (engine.DraftReviewActive || engine.StegoAnalysisActive);
            Button("StartButton").IsEnabled = ready && !scanning && !drafting;
            Button("ResumeButton").IsEnabled = ready && !scanning && !drafting && status != null && !String.IsNullOrEmpty(status.ResumeId);
            Button("CancelButton").IsEnabled = ready && scanning;
            Button("AiDraftButton").IsEnabled = ready && revision >= 0;
            foreach (string name in new[]
            {
                "FilterButton",
                "ResetButton",
                "GoButton",
                "LogButton",
                "MaintenanceButton",
                "PreviewTasksButton",
                "VaultButton"
            }

            )
                Button(name).IsEnabled = ready;
            Button("PreviousButton").IsEnabled = ready && page > 1;
            Button("NextButton").IsEnabled = ready && page < pageCount;
            Combo("ViewBox").IsEnabled = ready;
            foreach (string name in new[]
            {
                "CompliantButton",
                "NonCompliantButton",
                "UnreviewedButton",
                "RetryPreviewsButton",
                "RetainOriginalsButton",
                "CaptureEvidenceButton",
                "ClearSelectionButton"
            }

            )
                Button(name).IsEnabled = ready && count > 0;
            foreach (string name in new[]
            {
                "VerifyButton",
                "IdentityHistoryButton",
                "StoredOriginalButton",
                "ExportOriginalButton"
            }

            )
                Button(name).IsEnabled = ready && count == 1;
            if (count == 1 && Selected().Single().Record.HistoricalEvidence)
                Button("ExportOriginalButton").IsEnabled = false;
            Button("SelectPageButton").IsEnabled = ready && display != ReviewView.Quick && cards.Any(c => c.CanSelect);
            Button("ClearSelectionButton").IsEnabled = ready && display != ReviewView.Quick && count > 0;
            bool canUndo = ready && !undoInFlight && undoStack.Count > 0 && task == null;
            Button("UndoReviewButton").IsEnabled = Button("QuickUndoButton").IsEnabled = canUndo;
            string undoTip = canUndo ? "Undo last review (" + undoStack[undoStack.Count - 1].Items.Length + " item" + (undoStack[undoStack.Count - 1].Items.Length == 1 ? "" : "s") + ") (Ctrl+Z)" : "Undo the last review decision in this session (Ctrl+Z)";
            Button("UndoReviewButton").ToolTip = Button("QuickUndoButton").ToolTip = undoTip;
            Button("CancelWorkButton").Visibility = ready && (stegoTask != null || task != null || draftTask != null) ? Visibility.Visible : Visibility.Collapsed;
            Button("VaultButton").Content = ready && engine.VaultUnlocked ? "🔒 Lock Supervisor access" : "🔑 Unlock Supervisor access";
            UpdateWorkspace();
            UpdateStegoControls();
        }

        void Closing(object sender, CancelEventArgs args)
        {
            if (allowClose)
                return;
            args.Cancel = true;
            if (closing)
                return;
            closing = true;
            SaveWorkspace();
            UpdateControls();
            if (inspector != null)
                inspector.Close();
            if (protectedWindow != null)
                protectedWindow.Close();
            CloseDatabaseWindows();
            Get<Border>("ShutdownPanel").Visibility = Visibility.Visible;
            loader.CloseAsync();
            galleryAnimationTimer.Stop();
            galleryAnimations.CloseAsync();
            StopStegoPackage();
            ResetPanePreview();
            paneLoader.CloseAsync();
            if (switchingCatalog)
            {
                waitingOnClosePreference = true;
                Text("ShutdownStage", "Waiting for the pending preference save…");
            }
            else
                SaveBeforeClose();
        }

        void SaveBeforeClose()
        {
            Button("ShutdownRetryButton").Visibility = Button("ShutdownKeepSavedButton").Visibility = Visibility.Collapsed;
            Text("ShutdownStage", "Saving preferences and closing the database…");
            waitingOnClosePreference = false;
            if (engine == null)
                return;
            try
            {
                string save = SavePreferences(engine);
                if (save == null)
                {
                    engine.CloseAsync();
                    return;
                }

                waitingOnClosePreference = true;
                Queue(save, r =>
                {
                    if (r.Success)
                    {
                        waitingOnClosePreference = false;
                        engine.CloseAsync();
                    }
                    else
                        PreferenceCloseFailed(r.Error);
                });
            }
            catch (Exception error)
            {
                PreferenceCloseFailed(error.GetBaseException().Message);
            }
        }

        void PreferenceCloseFailed(string error)
        {
            waitingOnClosePreference = true;
            Text("ShutdownStage", "Preferences could not be saved. " + error);
            Button("ShutdownRetryButton").Visibility = Button("ShutdownKeepSavedButton").Visibility = Visibility.Visible;
        }

        void ShutdownTick()
        {
            UiResult result;
            if (engine != null)
                while (engine.TryTakeResult(out result))
                    DispatchResult(result);
            if (closingDatabase != null || waitingOnClosePreference)
                return;
            if (engine != null && !engine.Closed)
            {
                if (!String.IsNullOrEmpty(engine.CloseStage))
                    Text("ShutdownStage", engine.CloseStage);
                return;
            }

            if (!loader.Closed)
            {
                Text("ShutdownStage", "Database closed. Stopping preview workers…");
                return;
            }

            if (!paneLoader.Closed)
                return;
            if (!galleryAnimations.Closed)
                return;
            if (stegoProbe != null && !stegoProbe.IsCompleted)
                return;
            if (engine != null)
            {
                if (!databaseClosedAt.HasValue)
                {
                    databaseClosedAt = DateTime.UtcNow;
                    Text("ShutdownStage", "Database closed. Committed work is saved.");
                    Get<ProgressBar>("ShutdownProgress").IsIndeterminate = false;
                    Get<ProgressBar>("ShutdownProgress").Value = 100;
                    return;
                }

                if ((DateTime.UtcNow - databaseClosedAt.Value).TotalMilliseconds < 550)
                    return;
            }

            timer.Stop();
            allowClose = true;
            Window.Close();
        }

        public void Dispose()
        {
            timer.Stop();
            if (failureCloseTimer != null)
                failureCloseTimer.Stop();
            galleryAnimationTimer.Stop();
            galleryAnimations.Dispose();
            selection.Dispose();
            if (!loader.Closed)
                loader.Dispose();
            if (!paneLoader.Closed)
                paneLoader.Dispose();
            DisposeStegoPackage();
            if (engine != null && !engine.Closed)
                engine.Dispose();
            if (closingDatabase != null && !closingDatabase.Closed)
                closingDatabase.Dispose();
        }
    }
}
