using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MediaReviewer
{
    static class WorkflowSmoke
    {
        static T Field<T>(object owner, string name)
        {
            return (T)owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(owner);
        }

        static void Check(bool value, string message)
        {
            if (!value)
                throw new Exception(message);
        }

        static void Wait(Func<bool> condition)
        {
            var watch = Stopwatch.StartNew();
            while (!condition())
            {
                if (watch.Elapsed.TotalSeconds > 25)
                    throw new Exception("Workflow condition timed out");
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
                Thread.Sleep(10);
            }
        }

        static void Image(string path, byte red)
        {
            int width = 1200, height = 800;
            var pixels = new byte[width * height * 3];
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    int i = (y * width + x) * 3;
                    pixels[i] = (byte)(x % 251);
                    pixels[i + 1] = (byte)(y % 251);
                    pixels[i + 2] = red;
                }

            var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Rgb24, null, pixels, width * 3);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var file = File.Create(path))
                encoder.Save(file);
        }

        sealed class StatusClassifier : IDraftClassifier
        {
            public string Device
            {
                get
                {
                    return "Generated CPU";
                }
            }

            public double? Score(byte[] preview, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                return .6;
            }

            public void Dispose()
            {
            }
        }

        static void CheckStatus(ReviewerWindow controller, string database, string directory)
        {
            using (var db = new SqliteConnection(database, true))
            {
                string summary = (string)db.Scalar("SELECT message FROM diagnostics WHERE stage='Scan summary' ORDER BY id DESC LIMIT 1");
                Check(summary.Contains("7 files fingerprinted") && summary.Contains("1 skipped") && summary.Contains("1 preview failed") && summary.Contains("0 file read failures"), "Completion must distinguish unreadable previews from failed fingerprinting: " + summary);
                string id = (string)db.Scalar("SELECT id FROM scans ORDER BY rowid DESC LIMIT 1");
                Check(Catalog.ScanStateSummary(db, id, "running").StartsWith("Scan in progress.") && !Catalog.ScanStateSummary(db, id, "running").Contains("stopped"), "Active scans must not be reported as stopped.");
                Check(Catalog.FinishedFileJobs(new object[][] { new object[] { "file", "complete", 99L }, new object[] { "file", "failed", 1L }, new object[] { "file", "skipped", 2L }, new object[] { "file", "pending", 5L }, new object[] { "preview", "complete", 700L } }) == 102, "File jobs finished must include failed and skipped jobs, excluding pending/preview work.");
            }

            var window = controller.Window;
            Check(((Button)window.FindName("PreviousButton")).Content.ToString() == "← Previous" && ((Button)window.FindName("NextButton")).Content.ToString() == "Next →", "Pagination must use Previous and Next labels.");
            var engine = Field<ReviewerEngine>(controller, "engine");
            using (var release = new ManualResetEventSlim(false))
            {
                string operation = engine.EnqueueOperation("AI draft check", (db, token, progress) =>
                {
                    Thread.Sleep(220);
                    progress(414, -1, "items examined · Vulkan GPU - generated device");
                    while (!release.Wait(20))
                        token.ThrowIfCancellationRequested();
                    return "Generated check finished";
                });
                controller.GetType().GetField("draftTask", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(controller, operation);
                ((TextBlock)window.FindName("MessageText")).Text = "Gemma draft check queued…";
                try
                {
                    Wait(() => ((TextBlock)window.FindName("ActivityText")).Text.Contains("generated device"));
                    Check(((TextBlock)window.FindName("MessageText")).Text.Contains("check running"), "Running work must not continue to say queued");
                    string caption = ((TextBlock)window.FindName("ActivityText")).Text;
                    Check(caption == engine.GetOperationProgress(operation).Stage, "Operation progress must appear once: " + caption);
                    var shot = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                    shot.Render(window);
                    var encoded = new PngBitmapEncoder();
                    encoded.Frames.Add(BitmapFrame.Create(shot));
                    using (var output = File.Create(Path.Combine(directory, "status-window.png")))
                        encoded.Save(output);
                }
                finally
                {
                    release.Set();
                    Wait(() => engine.GetOperationProgress(operation).State != "running" && engine.GetOperationProgress(operation).State != "queued");
                    controller.GetType().GetField("draftTask", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(controller, null);
                }

                string draft = engine.RequestDraftReview(() => new StatusClassifier());
                Wait(() => !engine.DraftReviewActive);
                var completion = engine.GetOperationProgress(draft);
                Check(completion.State == "complete" && completion.Total == 6 && completion.Completed == 6, "AI progress needs the eligible total and examined count.");
                using (var db = new SqliteConnection(database, true))
                {
                    string summary = (string)db.Scalar("SELECT message FROM diagnostics WHERE stage='AI draft summary' ORDER BY id DESC LIMIT 1");
                    Check(summary.Contains("6 new scores saved") && summary.Contains("0 eligible items still lack") && summary.Contains("1 unreviewed items have no usable preview"), "AI completion must disclose scored and uncheckable items: " + summary);
                }
            }
        }

        internal static int Run(string directory, string mode)
        {
            Directory.CreateDirectory(directory);
            string root = Directory.CreateDirectory(Path.Combine(directory, "images")).FullName;
            int imageTotal = mode == "pagination" ? 22 : 6;
            int total = imageTotal + (mode == "status" ? 1 : 0);
            for (int i = 0; i < imageTotal; i++)
                Image(Path.Combine(root, i + ".png"), (byte)(i * 40));
            if (mode == "status")
            {
                File.WriteAllText(Path.Combine(root, "unsupported.svg"), "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"10\" height=\"10\"></svg>");
                File.WriteAllText(Path.Combine(root, "not-media.txt"), "Generated non-media document");
            }

            string database = Path.Combine(directory, "workflow.sqlite");
            using (var engine = ReviewerEngine.Open(database, true))
            {
                Wait(() => engine.Ready || engine.Faulted);
                Check(engine.Ready, engine.Status.Error);
                string scan = engine.StartScan(new ScanOptions { RootPath = root, WorkerCount = 1, Extensions = mode == "status" ? Formats.Deep : Formats.Quick });
                Wait(() => engine.Status.ScanId == scan && !engine.Status.RunningScan);
            }

            var app = new Application
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown
            };
            using (var controller = new ReviewerWindow(Program.ReadWindow(), false))
            {
                var window = controller.Window;
                window.Width = 1400;
                window.Height = 900;
                controller.Open(database, false);
                window.Show();
                var cards = Field<ObservableCollection<CardItem>>(controller, "cards");
                Wait(() => cards.Count == total && cards[0].Image != null);
                Wait(() => ((Button)window.FindName("SteganographyButton")).Visibility == Visibility.Visible);
                Check(!Field<StegoPackageInfo>(controller, "stegoPackage").FullCoverage, "Incomplete engine coverage must remain explicit");
                if (mode == "status")
                    CheckStatus(controller, database, directory);
                cards[0].IsSelected = true;
                if (mode == "status")
                {
                }
                else if (mode == "selection" || mode == "gallery")
                {
                    if (mode == "gallery")
                        ((Button)window.FindName("ThumbnailsModeButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var first = cards[0];
                    var next = cards[1];
                    ((Button)window.FindName("CompliantButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Wait(() => !cards.Contains(first) && ((TextBlock)window.FindName("MessageText")).Text == "Review saved.");
                    Check(next.IsSelected && ((Button)window.FindName("CompliantButton")).IsEnabled, "The previewed successor must be selected and immediately reviewable after a decision");
                    ((Button)window.FindName("CompliantButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Wait(() => !cards.Contains(next));
                    Check(cards.Count == 4 && cards[0].IsSelected, "Repeated decisions must advance without clicking another card");
                    var pending = cards[0];
                    var manuallySelected = cards[3];
                    ((Button)window.FindName("CompliantButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    pending.IsSelected = false;
                    manuallySelected.IsSelected = true;
                    Wait(() => !cards.Contains(pending));
                    Wait(() => Field<string>(controller, "pageRequest") == null);
                    Check(manuallySelected.IsSelected, "A newer manual selection must survive a pending review completion");
                    ((Button)window.FindName("ClearSelectionButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(!cards.Any(c => c.IsSelected) && !((Button)window.FindName("CompliantButton")).IsEnabled, "Explicit Clear must preserve an empty selection");
                    var batch = cards.Take(2).ToArray();
                    foreach (var card in batch)
                        card.IsSelected = true;
                    ((Button)window.FindName("CompliantButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Wait(() => batch.All(c => !cards.Contains(c)));
                    Check(cards.Count == 1 && !cards[0].IsSelected, "A batch decision must not implicitly select another item");
                    cards[0].IsSelected = true;
                    ((Button)window.FindName("CompliantButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Wait(() => cards.Count == 0);
                    Check(!((Button)window.FindName("CompliantButton")).IsEnabled, "Empty queues must disable decisions");
                    ((ComboBox)window.FindName("ViewBox")).SelectedIndex = 1;
                    Wait(() => cards.Count == 6);
                    cards[0].IsSelected = true;
                    var sameQueueNext = cards[1];
                    ((Button)window.FindName("CompliantButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Wait(() => sameQueueNext.IsSelected);
                    Check(cards.Count == 6, "Reviewing within the same bucket must advance without removing the saved item");
                }
                else if (mode == "pagination")
                {
                    ((ComboBox)window.FindName("PageSizeBox")).SelectedItem = 20;
                    Wait(() => cards.Count == 20);
                    var pageEditor = (TextBox)window.FindName("PageBox");
                    pageEditor.Focus();
                    pageEditor.SelectAll();
                    pageEditor.SelectedText = "2";
                    using (var db = new SqliteConnection(database, true))
                        controller.ApplyPage(Catalog.Page(db, new PageRequest { Page = 1, PageSize = 20 }));
                    Check(pageEditor.Text == "2", "A background page refresh must preserve the number being typed.");
                    ((Button)window.FindName("GoButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Wait(() => cards.Count == 2);
                    Check(Field<int>(controller, "page") == 2, "Jump must navigate using the edited number.");
                    ((Button)window.FindName("PreviousButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Wait(() => cards.Count == 20);
                    foreach (var card in cards)
                        card.IsSelected = false;
                    var last = cards[19];
                    var before = cards.Select(c => c.Record.GroupId).ToArray();
                    last.IsSelected = true;
                    ((Button)window.FindName("CompliantButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Wait(() => cards.Count == 20 && !cards.Contains(last) && cards.Any(c => c.IsSelected));
                    Check(cards[19].IsSelected && !before.Contains(cards[19].Record.GroupId), "Reviewing a page's last item must select the next item refilled from the following page");
                    ((TextBox)window.FindName("PageBox")).Text = "2";
                    ((Button)window.FindName("GoButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Wait(() => cards.Count == 1);
                    cards[0].IsSelected = true;
                    ((Button)window.FindName("CompliantButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Wait(() => cards.Count == 20 && cards.Any(c => c.IsSelected));
                    Check(((TextBox)window.FindName("PageBox")).Text == "1", "A shrinking final page must return to a valid page");
                    ((Button)window.FindName("CompliantButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    ((TextBox)window.FindName("SearchBox")).Text = "no-generated-image-matches-this";
                    ((Button)window.FindName("FilterButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Wait(() => cards.Count == 0 && Field<string>(controller, "pageRequest") == null);
                    Check(!((Button)window.FindName("CompliantButton")).IsEnabled, "Changing the filter during a save must cancel selection continuation");
                }
                else if (mode == "offline")
                {
                    var engine = Field<ReviewerEngine>(controller, "engine");
                    engine.RequestVaultUnlock(System.Text.Encoding.UTF8.GetBytes("generated offline review password"), true);
                    Wait(() => engine.VaultUnlocked);
                    var moved = cards[0].Record;
                    var deleted = cards[1].Record;
                    File.Move(Catalog.PreviewSourcePath(moved.RootPath, moved.RelativePath), Path.Combine(directory, "moved.png"));
                    File.Delete(Catalog.PreviewSourcePath(deleted.RootPath, deleted.RelativePath));
                    using (var db = new SqliteConnection(database, false))
                        db.Execute("UPDATE contents SET algorithm='sampled-sha256-v1',digest=?,sampling='generated offline candidate' WHERE id=?", new string ('a', 64), deleted.ContentId);
                    ((Button)window.FindName("SelectPageButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Check(cards.All(c => c.IsSelected), "Select page must include offline saved items.");
                    ((Button)window.FindName("NonCompliantButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Wait(() => Field<string>(controller, "task") == null);
                    Check(cards.Count == 0, "Missing originals must not block batch classification of saved items: " + ((TextBlock)window.FindName("MessageText")).Text);
                    Check(((TextBlock)window.FindName("MessageText")).Text.Contains("2") && ((TextBlock)window.FindName("MessageText")).Text.Contains("unavailable"), "Completion must disclose unavailable originals.");
                    using (var db = new SqliteConnection(database, true))
                    {
                        Check(Convert.ToInt64(db.Scalar("SELECT COUNT(*) FROM review_groups WHERE status='NON_COMPLIANT'")) == 6, "All selected historical and current items must be classified.");
                        Check(Convert.ToInt64(db.Scalar("SELECT COUNT(*) FROM original_links")) == 4, "Only accessible, verified originals may be marked retained.");
                        Check(Convert.ToInt64(db.Scalar("SELECT COUNT(*) FROM file_properties")) == 6, "Offline classification must preserve saved ownership and dates.");
                        Check((string)db.Scalar("SELECT algorithm FROM contents WHERE id=?", deleted.ContentId) == "sampled-sha256-v1", "An unavailable saved candidate must not be promoted to a full identity.");
                    }

                    ((ComboBox)window.FindName("ViewBox")).SelectedIndex = 2;
                    Wait(() => cards.Count == 6);
                    ((Button)window.FindName("SelectPageButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    ((Button)window.FindName("CaptureEvidenceButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Wait(() => Field<string>(controller, "task") == null);
                    Check(cards.Count == 0, "A mixed batch must retain historical Evidence when originals are missing.");
                    ((ComboBox)window.FindName("ViewBox")).SelectedIndex = 3;
                    Wait(() => cards.Count == 6);
                    Check(cards.Count(c => c.Record.HistoricalEvidence) == 2, "Evidence cards must identify both historical records.");
                    foreach (var card in cards)
                        card.IsSelected = false;
                    cards.First(c => c.Record.HistoricalEvidence).IsSelected = true;
                    Check(!((Button)window.FindName("ExportOriginalButton")).IsEnabled, "Historical Evidence must disable original export.");
                    ((Button)window.FindName("StoredOriginalButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Wait(() => window.OwnedWindows.OfType<Window>().Any(w => w.Title == "Historical Evidence"));
                    var history = window.OwnedWindows.OfType<Window>().Single(w => w.Title == "Historical Evidence");
                    Smoke.SaveGallery(history, Path.Combine(directory, "historical-evidence.png"));
                    history.Close();
                }
                else if (mode == "preview")
                {
                    Field<WorkspacePreferences>(controller, "workspace").PreviewWidth = 600;
                    ((ColumnDefinition)window.FindName("PreviewColumn")).Width = new GridLength(600);
                    controller.GetType().GetMethod("UpdateControls", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(controller, null);
                    window.UpdateLayout();
                    var detail = window.FindName("PaneDetailImage") as System.Windows.Controls.Image;
                    Check(detail != null, "The right pane must have a separate source-resolution image");
                    try
                    {
                        Wait(() => detail.Source != null && ((BitmapSource)detail.Source).PixelWidth > 256);
                    }
                    catch (Exception error)
                    {
                        var stage = (TextBlock)window.FindName("PanePreviewStatus");
                        var pane = (FrameworkElement)window.FindName("PreviewPane");
                        throw new Exception("Source preview failed: " + stage.Text + " | " + stage.ToolTip + " | pane " + pane.IsVisible + " " + pane.ActualWidth + "x" + pane.ActualHeight + " | desired " + Field<int>(controller, "paneDesired") + " decoded " + Field<int>(controller, "paneDecodeSide") + " | image " + (detail.Source == null ? "none" : ((BitmapSource)detail.Source).PixelWidth.ToString()), error);
                    }

                    Check(((BitmapSource)detail.Source).PixelWidth > 256, "The right pane must decode original detail beyond its thumbnail");
                    var previous = detail.Source;
                    cards[0].IsSelected = false;
                    cards[1].IsSelected = true;
                    cards[1].IsSelected = false;
                    cards[2].IsSelected = true;
                    Check(detail.Source == null, "Changing the preview target must immediately clear the previous source image");
                    Wait(() =>
                    {
                        var current = Field<MediaRow>(controller, "paneSource");
                        return detail.Source != null && !ReferenceEquals(previous, detail.Source) && current != null && current.GroupId == cards[2].Record.GroupId;
                    });
                    Check(((BitmapSource)detail.Source).PixelWidth > 256, "Rapid selection must retain source detail");
                    var thumbnail = cards[2].Image;
                    cards[2].SetImage(null, "Generated saved-thumbnail failure");
                    window.UpdateLayout();
                    var placeholder = ((System.Windows.Controls.Grid)detail.Parent).Children.OfType<TextBlock>().First();
                    Check(placeholder.Visibility == Visibility.Collapsed, "A successful source preview must hide saved-thumbnail error text");
                    cards[2].SetImage(thumbnail, null);
                    Smoke.SaveGallery(window, Path.Combine(directory, "source-preview.png"));
                    var selected = cards[2].Record;
                    string original = Catalog.PreviewSourcePath(selected.RootPath, selected.RelativePath);
                    File.Move(original, original + ".offline");
                    try
                    {
                        controller.GetType().GetMethod("ResetPanePreview", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(controller, null);
                        Wait(() => ((TextBlock)window.FindName("PanePreviewStatus")).Text == "Saved preview — source unavailable");
                        Check(detail.Source == null && cards[2].Image != null, "Offline fallback must retain only the saved thumbnail");
                    }
                    finally
                    {
                        File.Move(original + ".offline", original);
                    }
                }
                else if (mode == "archive")
                    CheckArchiveIndependence(root);
                else
                    throw new ArgumentException("Unknown workflow check");
                window.Close();
                Wait(() => Field<bool>(controller, "allowClose"));
            }

            app.Shutdown();
            Console.WriteLine("Workflow " + mode + " passed.");
            return 0;
        }

        static void CheckArchiveIndependence(string root)
        {
            string original = Path.Combine(root, "0.png"), archive = Path.Combine(root, "sample.zip");
            using (var file = File.Create(archive))
            using (var zip = new System.IO.Compression.ZipArchive(file, System.IO.Compression.ZipArchiveMode.Create))
            using (var entry = zip.CreateEntry("image.png").Open())
            using (var input = File.OpenRead(original))
                input.CopyTo(entry);
            Preview.CreateExpected(original, -1, 0, null, 512, InspectionPlan.EncodedLimit);
            var host = typeof(Preview).GetField("inspectionHost", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            var gate = Field<object>(host, "gate");
            var loader = new MediaLoader(true);
            Monitor.Enter(gate);
            try
            {
                loader.QueueInspect(new MediaRow { GroupId = 99, ContentId = 99, RootPath = root, RelativePath = "sample.zip" + Archives.Separator + "image.png", Size = -1 }, 1, 512);
                MediaLoadResult result = null;
                bool received = false;
                var clock = Stopwatch.StartNew();
                while (clock.Elapsed.TotalSeconds < 3 && !(received = loader.TryTakeResult(out result)))
                    Thread.Sleep(10);
                Check(received && result.Image != null, "Archived pane previews must complete without waiting for the shared Inspect decoder");
            }
            finally
            {
                Monitor.Exit(gate);
                loader.Dispose();
            }
        }
    }
}
