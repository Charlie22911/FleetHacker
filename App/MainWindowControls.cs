using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace MediaReviewer
{
    sealed partial class ReviewerWindow
    {
        readonly MainWindowControls mainControls;

        // MainWindow.xaml is loaded at runtime by the portable host. Bind its named controls once
        // so a missing or mistyped element is reported during setup instead of a later UI update.
        sealed class MainWindowControls
        {
            internal readonly Button AboutButton;
            internal readonly ProgressBar ActivityProgress;
            internal readonly TextBlock ActivityText;
            internal readonly TextBox AgeBox;
            internal readonly Button AiDraftButton;
            internal readonly Button BrowseButton;
            internal readonly Button CancelButton;
            internal readonly Button CancelWorkButton;
            internal readonly Button CaptureEvidenceButton;
            internal readonly ItemsControl CardList;
            internal readonly Button CatalogButton;
            internal readonly Button ClearNotesButton;
            internal readonly Button ClearSelectionButton;
            internal readonly FrameworkElement CompactQueues;
            internal readonly Button CompliantButton;
            internal readonly TextBlock DatabaseLabel;
            internal readonly Border EmptyPanel;
            internal readonly TextBlock EmptyText;
            internal readonly TextBlock EmptyTitle;
            internal readonly Button ExportOriginalButton;
            internal readonly Button FilterButton;
            internal readonly Expander FiltersExpander;
            internal readonly ComboBox FitBox;
            internal readonly TextBox FolderBox;
            internal readonly Button FormatsButton;
            internal readonly ScrollViewer GalleryScroll;
            internal readonly Button GoButton;
            internal readonly Button HelpButton;
            internal readonly Button IdentityHistoryButton;
            internal readonly Button ListModeButton;
            internal readonly Button LogButton;
            internal readonly Button MaintenanceButton;
            internal readonly TextBlock MessageText;
            internal readonly ComboBox ModeBox;
            internal readonly Button NextButton;
            internal readonly Button NonCompliantButton;
            internal readonly Button NoteTagFollowUpButton;
            internal readonly Button NoteTagGameButton;
            internal readonly Button NoteTagPersonalButton;
            internal readonly Button NoteTagRenamedButton;
            internal readonly Button NoteTagUnauthorizedButton;
            internal readonly TextBox NotesBox;
            internal readonly Button OptionsButton;
            internal readonly TextBox PageBox;
            internal readonly TextBlock PageLabel;
            internal readonly ComboBox PageSizeBox;
            internal readonly FrameworkElement PaginationBar;
            internal readonly Button PaneCaseButton;
            internal readonly Image PaneDetailImage;
            internal readonly Button PaneDetailsButton;
            internal readonly Button PaneInspectButton;
            internal readonly Button PaneOpenButton;
            internal readonly TextBlock PanePreviewStatus;
            internal readonly TextBlock PaneSelectionStatus;
            internal readonly TextBlock PreferencesText;
            internal readonly ColumnDefinition PreviewColumn;
            internal readonly GridSplitter PreviewDivider;
            internal readonly FrameworkElement PreviewEdge;
            internal readonly FrameworkElement PreviewPane;
            internal readonly Button PreviewPaneButton;
            internal readonly Button PreviewTasksButton;
            internal readonly Button PreviousButton;
            internal readonly FrameworkElement QueueSidebar;
            internal readonly Button QueueSidebarButton;
            internal readonly Image QuickBaseImage;
            internal readonly Button QuickCompliantButton;
            internal readonly Image QuickDetailImage;
            internal readonly Button QuickFullScreenButton;
            internal readonly Border QuickGestureBadge;
            internal readonly TextBlock QuickGestureLabel;
            internal readonly Grid QuickImageHost;
            internal readonly Button QuickInspectButton;
            internal readonly Button QuickModeButton;
            internal readonly Button QuickNextButton;
            internal readonly Button QuickNonCompliantButton;
            internal readonly FrameworkElement QuickPane;
            internal readonly TextBlock QuickPositionBadge;
            internal readonly Button QuickPreviousButton;
            internal readonly Button QuickRotateLeftButton;
            internal readonly Button QuickRotateRightButton;
            internal readonly FrameworkElement QuickSlide;
            internal readonly Grid QuickStage;
            internal readonly Button QuickUndoButton;
            internal readonly ContentControl QuickVideoHost;
            internal readonly Grid QuickVideoSurface;
            internal readonly Button QuickZoomInButton;
            internal readonly Button QuickZoomOutButton;
            internal readonly Button QuickZoomResetButton;
            internal readonly FrameworkElement QuickZoomSurface;
            internal readonly Button RefreshViewButton;
            internal readonly Button ResetButton;
            internal readonly Button ResumeButton;
            internal readonly Button RetainOriginalsButton;
            internal readonly Button RetryPreferencesButton;
            internal readonly Button RetryPreviewsButton;
            internal readonly Grid ReviewArea;
            internal readonly ListView ReviewList;
            internal readonly Expander ReviewNotesExpander;
            internal readonly TextBox ReviewerBox;
            internal readonly Button ScanCogButton;
            internal readonly Expander ScanSettingsExpander;
            internal readonly TextBox SearchBox;
            internal readonly Button SelectPageButton;
            internal readonly TextBlock SelectionLabel;
            internal readonly Button SettingsCogButton;
            internal readonly Button ShutdownKeepSavedButton;
            internal readonly Border ShutdownPanel;
            internal readonly ProgressBar ShutdownProgress;
            internal readonly Button ShutdownRetryButton;
            internal readonly TextBlock ShutdownStage;
            internal readonly FrameworkElement SidebarEdge;
            internal readonly ComboBox SmartFilterBox;
            internal readonly ComboBox SortBox;
            internal readonly TextBox SourceBox;
            internal readonly Button StartButton;
            internal readonly FrameworkElement StatusPanel;
            internal readonly Button SteganographyButton;
            internal readonly Button StoredOriginalButton;
            internal readonly Button ThemeButton;
            internal readonly Slider ThumbnailSize;
            internal readonly Button ThumbnailsModeButton;
            internal readonly FrameworkElement TopControls;
            internal readonly Button TopControlsButton;
            internal readonly FrameworkElement TopControlsEdge;
            internal readonly FrameworkElement TopHeaderBar;
            internal readonly ComboBox TypeBox;
            internal readonly Button UndoReviewButton;
            internal readonly Button UnreviewedButton;
            internal readonly Button VaultButton;
            internal readonly Button VerifyButton;
            internal readonly ComboBox ViewBox;
            internal readonly ComboBox WorkerBox;
            internal readonly ComboBox[] SummaryChoices;
            internal readonly TextBox[] SummaryInputs;
            internal readonly Button[] DatabaseActions;
            internal readonly Button[] SelectionActions;
            internal readonly Button[] SingleItemActions;
            internal readonly Button[] Queues;
            internal readonly Button[] NoteTags;
            internal readonly FrameworkElement[] FullScreenChrome;

            internal MainWindowControls(Window window)
            {
                AboutButton = Require<Button>(window, "AboutButton");
                ActivityProgress = Require<ProgressBar>(window, "ActivityProgress");
                ActivityText = Require<TextBlock>(window, "ActivityText");
                AgeBox = Require<TextBox>(window, "AgeBox");
                AiDraftButton = Require<Button>(window, "AiDraftButton");
                BrowseButton = Require<Button>(window, "BrowseButton");
                CancelButton = Require<Button>(window, "CancelButton");
                CancelWorkButton = Require<Button>(window, "CancelWorkButton");
                CaptureEvidenceButton = Require<Button>(window, "CaptureEvidenceButton");
                CardList = Require<ItemsControl>(window, "CardList");
                CatalogButton = Require<Button>(window, "CatalogButton");
                ClearNotesButton = Require<Button>(window, "ClearNotesButton");
                ClearSelectionButton = Require<Button>(window, "ClearSelectionButton");
                CompactQueues = Require<FrameworkElement>(window, "CompactQueues");
                CompliantButton = Require<Button>(window, "CompliantButton");
                DatabaseLabel = Require<TextBlock>(window, "DatabaseLabel");
                EmptyPanel = Require<Border>(window, "EmptyPanel");
                EmptyText = Require<TextBlock>(window, "EmptyText");
                EmptyTitle = Require<TextBlock>(window, "EmptyTitle");
                ExportOriginalButton = Require<Button>(window, "ExportOriginalButton");
                FilterButton = Require<Button>(window, "FilterButton");
                FiltersExpander = Require<Expander>(window, "FiltersExpander");
                FitBox = Require<ComboBox>(window, "FitBox");
                FolderBox = Require<TextBox>(window, "FolderBox");
                FormatsButton = Require<Button>(window, "FormatsButton");
                GalleryScroll = Require<ScrollViewer>(window, "GalleryScroll");
                GoButton = Require<Button>(window, "GoButton");
                HelpButton = Require<Button>(window, "HelpButton");
                IdentityHistoryButton = Require<Button>(window, "IdentityHistoryButton");
                ListModeButton = Require<Button>(window, "ListModeButton");
                LogButton = Require<Button>(window, "LogButton");
                MaintenanceButton = Require<Button>(window, "MaintenanceButton");
                MessageText = Require<TextBlock>(window, "MessageText");
                ModeBox = Require<ComboBox>(window, "ModeBox");
                NextButton = Require<Button>(window, "NextButton");
                NonCompliantButton = Require<Button>(window, "NonCompliantButton");
                NoteTagFollowUpButton = Require<Button>(window, "NoteTagFollowUpButton");
                NoteTagGameButton = Require<Button>(window, "NoteTagGameButton");
                NoteTagPersonalButton = Require<Button>(window, "NoteTagPersonalButton");
                NoteTagRenamedButton = Require<Button>(window, "NoteTagRenamedButton");
                NoteTagUnauthorizedButton = Require<Button>(window, "NoteTagUnauthorizedButton");
                NotesBox = Require<TextBox>(window, "NotesBox");
                OptionsButton = Require<Button>(window, "OptionsButton");
                PageBox = Require<TextBox>(window, "PageBox");
                PageLabel = Require<TextBlock>(window, "PageLabel");
                PageSizeBox = Require<ComboBox>(window, "PageSizeBox");
                PaginationBar = Require<FrameworkElement>(window, "PaginationBar");
                PaneCaseButton = Require<Button>(window, "PaneCaseButton");
                PaneDetailImage = Require<Image>(window, "PaneDetailImage");
                PaneDetailsButton = Require<Button>(window, "PaneDetailsButton");
                PaneInspectButton = Require<Button>(window, "PaneInspectButton");
                PaneOpenButton = Require<Button>(window, "PaneOpenButton");
                PanePreviewStatus = Require<TextBlock>(window, "PanePreviewStatus");
                PaneSelectionStatus = Require<TextBlock>(window, "PaneSelectionStatus");
                PreferencesText = Require<TextBlock>(window, "PreferencesText");
                PreviewColumn = Require<ColumnDefinition>(window, "PreviewColumn");
                PreviewDivider = Require<GridSplitter>(window, "PreviewDivider");
                PreviewEdge = Require<FrameworkElement>(window, "PreviewEdge");
                PreviewPane = Require<FrameworkElement>(window, "PreviewPane");
                PreviewPaneButton = Require<Button>(window, "PreviewPaneButton");
                PreviewTasksButton = Require<Button>(window, "PreviewTasksButton");
                PreviousButton = Require<Button>(window, "PreviousButton");
                QueueSidebar = Require<FrameworkElement>(window, "QueueSidebar");
                QueueSidebarButton = Require<Button>(window, "QueueSidebarButton");
                QuickBaseImage = Require<Image>(window, "QuickBaseImage");
                QuickCompliantButton = Require<Button>(window, "QuickCompliantButton");
                QuickDetailImage = Require<Image>(window, "QuickDetailImage");
                QuickFullScreenButton = Require<Button>(window, "QuickFullScreenButton");
                QuickGestureBadge = Require<Border>(window, "QuickGestureBadge");
                QuickGestureLabel = Require<TextBlock>(window, "QuickGestureLabel");
                QuickImageHost = Require<Grid>(window, "QuickImageHost");
                QuickInspectButton = Require<Button>(window, "QuickInspectButton");
                QuickModeButton = Require<Button>(window, "QuickModeButton");
                QuickNextButton = Require<Button>(window, "QuickNextButton");
                QuickNonCompliantButton = Require<Button>(window, "QuickNonCompliantButton");
                QuickPane = Require<FrameworkElement>(window, "QuickPane");
                QuickPositionBadge = Require<TextBlock>(window, "QuickPositionBadge");
                QuickPreviousButton = Require<Button>(window, "QuickPreviousButton");
                QuickRotateLeftButton = Require<Button>(window, "QuickRotateLeftButton");
                QuickRotateRightButton = Require<Button>(window, "QuickRotateRightButton");
                QuickSlide = Require<FrameworkElement>(window, "QuickSlide");
                QuickStage = Require<Grid>(window, "QuickStage");
                QuickUndoButton = Require<Button>(window, "QuickUndoButton");
                QuickVideoHost = Require<ContentControl>(window, "QuickVideoHost");
                QuickVideoSurface = Require<Grid>(window, "QuickVideoSurface");
                QuickZoomInButton = Require<Button>(window, "QuickZoomInButton");
                QuickZoomOutButton = Require<Button>(window, "QuickZoomOutButton");
                QuickZoomResetButton = Require<Button>(window, "QuickZoomResetButton");
                QuickZoomSurface = Require<FrameworkElement>(window, "QuickZoomSurface");
                RefreshViewButton = Require<Button>(window, "RefreshViewButton");
                ResetButton = Require<Button>(window, "ResetButton");
                ResumeButton = Require<Button>(window, "ResumeButton");
                RetainOriginalsButton = Require<Button>(window, "RetainOriginalsButton");
                RetryPreferencesButton = Require<Button>(window, "RetryPreferencesButton");
                RetryPreviewsButton = Require<Button>(window, "RetryPreviewsButton");
                ReviewArea = Require<Grid>(window, "ReviewArea");
                ReviewList = Require<ListView>(window, "ReviewList");
                ReviewNotesExpander = Require<Expander>(window, "ReviewNotesExpander");
                ReviewerBox = Require<TextBox>(window, "ReviewerBox");
                ScanCogButton = Require<Button>(window, "ScanCogButton");
                ScanSettingsExpander = Require<Expander>(window, "ScanSettingsExpander");
                SearchBox = Require<TextBox>(window, "SearchBox");
                SelectPageButton = Require<Button>(window, "SelectPageButton");
                SelectionLabel = Require<TextBlock>(window, "SelectionLabel");
                SettingsCogButton = Require<Button>(window, "SettingsCogButton");
                ShutdownKeepSavedButton = Require<Button>(window, "ShutdownKeepSavedButton");
                ShutdownPanel = Require<Border>(window, "ShutdownPanel");
                ShutdownProgress = Require<ProgressBar>(window, "ShutdownProgress");
                ShutdownRetryButton = Require<Button>(window, "ShutdownRetryButton");
                ShutdownStage = Require<TextBlock>(window, "ShutdownStage");
                SidebarEdge = Require<FrameworkElement>(window, "SidebarEdge");
                SmartFilterBox = Require<ComboBox>(window, "SmartFilterBox");
                SortBox = Require<ComboBox>(window, "SortBox");
                SourceBox = Require<TextBox>(window, "SourceBox");
                StartButton = Require<Button>(window, "StartButton");
                StatusPanel = Require<FrameworkElement>(window, "StatusPanel");
                SteganographyButton = Require<Button>(window, "SteganographyButton");
                StoredOriginalButton = Require<Button>(window, "StoredOriginalButton");
                ThemeButton = Require<Button>(window, "ThemeButton");
                ThumbnailSize = Require<Slider>(window, "ThumbnailSize");
                ThumbnailsModeButton = Require<Button>(window, "ThumbnailsModeButton");
                TopControls = Require<FrameworkElement>(window, "TopControls");
                TopControlsButton = Require<Button>(window, "TopControlsButton");
                TopControlsEdge = Require<FrameworkElement>(window, "TopControlsEdge");
                TopHeaderBar = Require<FrameworkElement>(window, "TopHeaderBar");
                TypeBox = Require<ComboBox>(window, "TypeBox");
                UndoReviewButton = Require<Button>(window, "UndoReviewButton");
                UnreviewedButton = Require<Button>(window, "UnreviewedButton");
                VaultButton = Require<Button>(window, "VaultButton");
                VerifyButton = Require<Button>(window, "VerifyButton");
                ViewBox = Require<ComboBox>(window, "ViewBox");
                WorkerBox = Require<ComboBox>(window, "WorkerBox");
                SummaryChoices = new[]
                {
                    ModeBox, WorkerBox, TypeBox,
                    SmartFilterBox, SortBox
                };
                SummaryInputs = new[]
                {
                    AgeBox, FolderBox, ReviewerBox,
                    NotesBox
                };
                DatabaseActions = new[]
                {
                    FilterButton, ResetButton, GoButton,
                    LogButton, MaintenanceButton, PreviewTasksButton,
                    VaultButton
                };
                SelectionActions = new[]
                {
                    CompliantButton, NonCompliantButton, UnreviewedButton,
                    RetryPreviewsButton, RetainOriginalsButton, CaptureEvidenceButton,
                    ClearSelectionButton
                };
                SingleItemActions = new[]
                {
                    VerifyButton, IdentityHistoryButton, StoredOriginalButton,
                    ExportOriginalButton
                };
                Queues = new[]
                {
                    Require<Button>(window, "Queue0"),
                    Require<Button>(window, "Queue1"),
                    Require<Button>(window, "Queue2"),
                    Require<Button>(window, "Queue3"),
                    Require<Button>(window, "Queue4"),
                    Require<Button>(window, "Queue5")
                };
                NoteTags = new[]
                {
                    NoteTagPersonalButton, NoteTagUnauthorizedButton, NoteTagRenamedButton,
                    NoteTagGameButton, NoteTagFollowUpButton
                };
                FullScreenChrome = new[] { SidebarEdge, TopHeaderBar, TopControlsEdge, PaginationBar, StatusPanel };
            }

            static T Require<T>(Window window, string name) where T : class
            {
                var control = window.FindName(name) as T;
                if (control == null)
                    throw new InvalidOperationException("MainWindow.xaml requires " + typeof(T).Name + " named " + name + ".");
                return control;
            }
        }
    }
}
