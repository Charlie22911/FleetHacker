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
            style.Setters.Add(new Setter(Image.StretchProperty, Tag(mainControls.FitBox) == "Uniform" ? Stretch.Uniform : Stretch.UniformToFill));
            style.Setters.Add(new Setter(Image.HorizontalAlignmentProperty, HorizontalAlignment.Center));
            style.Setters.Add(new Setter(Image.VerticalAlignmentProperty, VerticalAlignment.Center));
            Window.Resources["ThumbnailStyle"] = style;
        }

        void ResetView()
        {
            mainControls.SearchBox.Clear();
            mainControls.FolderBox.Clear();
            columnSort = null;
            mainControls.TypeBox.SelectedIndex = 0;
            mainControls.SmartFilterBox.SelectedIndex = 0;
            mainControls.SortBox.SelectedIndex = 0;
            mainControls.FitBox.SelectedIndex = 0;
            UpdateColumnHeaders();
            NewPage(1);
        }

        void GoToPage()
        {
            int requested;
            if (!Int32.TryParse(mainControls.PageBox.Text, out requested) || requested < 1 || requested > pageCount)
                throw new ArgumentException("Enter a page from 1 to " + pageCount + ".");
            NewPage(requested);
        }

        void NewPage(int target)
        {
            if (!Ready)
                return;
            pageSearch = mainControls.SearchBox.Text;
            pageFolder = mainControls.FolderBox.Text;
            page = Math.Max(1, target);
            quickIndex = 0;
            view.Advance();
            refresh = true;
            pageNumberEdited = false;
            SetPageNumber();
            ClearCards();
            mainControls.GalleryScroll.ScrollToTop();
        }

        void ReadPage()
        {
            var request = new PageRequest
            {
                Generation = view.Current,
                Bucket = BucketKeys[bucket],
                Page = page,
                PageSize = Number(mainControls.PageSizeBox),
                Search = pageSearch,
                Folder = pageFolder,
                Type = Tag(mainControls.TypeBox),
                Filter = Tag(mainControls.SmartFilterBox),
                Sort = columnSort ?? Tag(mainControls.SortBox),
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
            Text(mainControls.PageLabel, "Page " + page + " of " + pageCount + " · " + result.Total.ToString("N0") + " matching items");
            marqoThreshold = result.MarqoThreshold;
            gemmaThreshold = result.GemmaThreshold;
            useGemma = result.UseGemma;
            gemmaCpuOnly = result.GemmaCpuOnly;
            gemmaCriteria = result.GemmaCriteria;
            gemmaSide = result.GemmaSide;
            gemmaCustomCriteria = result.GemmaCustomCriteria;
            gemmaCustomThreshold = result.GemmaCustomThreshold;
            gemmaSettingsLoaded = true;
            mainControls.Queues[4].ToolTip = "Suggestions from " + (useGemma ? "Gemma 4 E2B" : "Marqo") + ", highest score first by default.";
            for (int i = 0; i < BucketNames.Length; i++)
                mainControls.Queues[i].Content = ((ComboBoxItem)mainControls.ViewBox.Items[i]).Content = BucketIcons[i] + BucketNames[i] + " (" + (i == 4 ? result.AiTotal : i == 5 ? result.StegoTotal : result.Totals[i]).ToString("N0") + ")";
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

            mainControls.EmptyPanel.Visibility = cards.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ContinueReviewSelection();
            bool filtered = !String.IsNullOrWhiteSpace(pageSearch) || !String.IsNullOrWhiteSpace(pageFolder) || !String.IsNullOrEmpty(Tag(mainControls.TypeBox)) || !String.IsNullOrEmpty(Tag(mainControls.SmartFilterBox));
            Text(mainControls.EmptyTitle, bucket == 3 && filtered ? "🔒 Evidence details require unlock" : "🎉 All clear in this view!");
            Text(mainControls.EmptyText, bucket == 3 && filtered ? "Clear search and filters to browse Evidence items. Unlock a saved original to view its authenticated capture details." : "Nothing matches right now — try scanning a folder, switching spaces on the left, or clearing your filters.");
            if (bucket == 5 && cards.Count == 0)
            {
                Text(mainControls.EmptyTitle, "No steganography findings to review");
                Text(mainControls.EmptyText, "Run Hidden data scan to check photos for hidden data. Suspect photos appear here with scan details in their notes.");
            }

            if (bucket == 4 && cards.Count == 0)
            {
                Text(mainControls.EmptyTitle, "No matching AI suggestions");
                Text(mainControls.EmptyText, "Run an AI draft check on your database, adjust the threshold, or clear the active filters.");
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
                mainControls.PageBox.Text = page.ToString(CultureInfo.InvariantCulture);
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
    }
}
