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
    sealed partial class ReviewerWindow
    {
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
                mainControls.ReviewList.ScrollIntoView(next);
            else
            {
                var tile = mainControls.CardList.ItemContainerGenerator.ContainerFromItem(next) as FrameworkElement;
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
                string label = reviewer ?? mainControls.ReviewerBox.Text, draft = notes ?? mainControls.NotesBox.Text;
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
                Reviewer = reviewer ?? mainControls.ReviewerBox.Text,
                Notes = notes ?? mainControls.NotesBox.Text,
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
    }
}
