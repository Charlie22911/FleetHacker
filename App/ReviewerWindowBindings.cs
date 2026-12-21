using System;
using System.Linq;
using System.Windows.Controls;
using System.Windows.Input;

namespace MediaReviewer
{
    sealed partial class ReviewerWindow
    {
        void BindScanControls()
        {
            Click(mainControls.CatalogButton, ChooseDatabase);
            Click(mainControls.BrowseButton, () =>
            {
                string selected = ChooseFolder("Choose a media source", mainControls.SourceBox.Text);
                if (selected != null)
                    mainControls.SourceBox.Text = selected;
            });
            Click(mainControls.StartButton, StartScan);
            Click(mainControls.ResumeButton, () => engine.ResumeScan(status.ResumeId, Number(mainControls.WorkerBox)));
            Click(mainControls.CancelButton, () => engine.CancelScan());
            Click(mainControls.AiDraftButton, ShowDraftReview);
            Click(mainControls.FormatsButton, ChooseFormats);
            Click(mainControls.OptionsButton, ChooseOptions);
            foreach (FormatFamily family in Formats.Families)
                mainControls.TypeBox.Items.Add(new ComboBoxItem { Content = family.Label, Tag = family.Key });
            mainControls.ViewBox.SelectionChanged += (s, e) =>
            {
                if (restoringBucket || mainControls.ViewBox.SelectedIndex < 0)
                    return;
                int requested = mainControls.ViewBox.SelectedIndex;
                if (requested == 3 && Ready && !engine.VaultUnlocked)
                {
                    restoringBucket = true;
                    try
                    {
                        mainControls.ViewBox.SelectedIndex = bucket;
                    }
                    finally
                    {
                        restoringBucket = false;
                    }

                    Guard(() => Unlock(() =>
                    {
                        if (Ready)
                            mainControls.ViewBox.SelectedIndex = 3;
                    }));
                    return;
                }

                bucket = requested;
                NewPage(1);
            };
        }

        void BindPageControls()
        {
            Click(mainControls.FilterButton, () => NewPage(1));
            Click(mainControls.ResetButton, ResetView);
            Click(mainControls.PreviousButton, () => NewPage(page - 1));
            Click(mainControls.NextButton, () => NewPage(page + 1));
            Click(mainControls.GoButton, GoToPage);
            mainControls.PageBox.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    e.Handled = true;
                    Guard(GoToPage);
                }
            };
            mainControls.PageBox.TextChanged += (s, e) =>
            {
                if (!settingPageNumber)
                    pageNumberEdited = true;
            };
            mainControls.SearchBox.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    e.Handled = true;
                    NewPage(1);
                }
            };
            mainControls.PageSizeBox.SelectionChanged += (s, e) => NewPage(1);
            mainControls.SortBox.SelectionChanged += (s, e) =>
            {
                columnSort = null;
                NewPage(1);
            };
            mainControls.TypeBox.SelectionChanged += (s, e) => NewPage(1);
            mainControls.SmartFilterBox.SelectionChanged += (s, e) => NewPage(1);
            mainControls.FitBox.SelectionChanged += (s, e) => SetFit();
        }

        void BindReviewControls()
        {
            Click(mainControls.SelectPageButton, () => SelectAll(true));
            Click(mainControls.ClearSelectionButton, () => SelectAll(false));
            Click(mainControls.CompliantButton, () => ReviewWorkspaceItems("COMPLIANT"));
            Click(mainControls.UnreviewedButton, () => ReviewWorkspaceItems("TO_REVIEW"));
            Click(mainControls.NonCompliantButton, () => ReviewWorkspaceItems("NON_COMPLIANT"));
            Click(mainControls.CaptureEvidenceButton, () => ReviewWorkspaceItems("EVIDENCE"));
            Click(mainControls.UndoReviewButton, UndoLastReview);
            foreach (var tagButton in mainControls.NoteTags)
                Click(tagButton, () => AppendNoteTag(mainControls.NotesBox, (string)tagButton.Tag));

            Click(mainControls.ClearNotesButton, () => mainControls.NotesBox.Clear());
            Click(mainControls.RetryPreviewsButton, () => Work(engine.RequestPreviewRetry(Selected().Select(c => c.Record.GroupId).ToArray()), "Preview retry"));
            Click(mainControls.VaultButton, () =>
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
            Click(mainControls.StoredOriginalButton, () => Original(Selected().Single().Record));
            Click(mainControls.ExportOriginalButton, () => ExportOriginal(Selected().Single().Record));
            Click(mainControls.RetainOriginalsButton, RetainOriginals);
        }

        void BindMaintenanceControls()
        {
            Click(mainControls.MaintenanceButton, Maintenance);
            Click(mainControls.PreviewTasksButton, PreviewTasks);
            Click(mainControls.VerifyButton, () => Verify(Selected().Single().Record));
            Click(mainControls.IdentityHistoryButton, () => Work(engine.RequestIdentityHistory(Selected().Single().Record.GroupId), "Identity history", r => ShowText("Identity history", r.Value)));
            Click(mainControls.LogButton, () => Queue(engine.RequestLog(), r =>
            {
                if (r.Success)
                    ShowText("Log", r.Value);
                else
                    Message(r.Error);
            }));
            Click(mainControls.CancelWorkButton, () =>
            {
                string active = stegoTask ?? draftTask ?? task;
                if (active != null)
                    engine.CancelOperation(active);
            });
            Click(mainControls.RetryPreferencesButton, LoadPreferences);
            Click(mainControls.ShutdownRetryButton, SaveBeforeClose);
            Click(mainControls.ShutdownKeepSavedButton, () =>
            {
                waitingOnClosePreference = false;
                engine.CloseAsync();
            });
            Click(mainControls.HelpButton, () => ShowText("Help", "Create or open a database on a local drive. Choose a local folder, mapped drive or UNC media source. The sidebar holds the review queues, view modes and database tools. Use the arrows at the panel edges to collapse or reopen them. Drag the thin preview divider immediately to the left of its arrow to resize it.\n\nDouble-click an item to open Inspect without changing the view. Choose Quick Review in the sidebar for directional review. Swipe or drag left for the previous item, right for the next item, up for Compliant, or down for Non-compliant. The arrow keys do the same when the image is focused. Use Details / notes or Inspect for a closer look.\n\nQuick scans common images and video. Deep also includes RAW and AppData. Use Resume scan after a cancellation.\n\nNew databases encrypt saved previews, notes and review data. Use the database password to open the workspace. The separate Supervisor password unlocks retained originals, including Evidence. Earlier unencrypted databases remain readable; use Save encrypted database copy to protect a new copy. Keep passwords safe: there is no password recovery. Original media in source folders and deliberately exported files keep their own protection."));
            Click(mainControls.AboutButton, About);
        }
    }
}
