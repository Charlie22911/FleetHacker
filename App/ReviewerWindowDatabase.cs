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
            Text(mainControls.ActivityText, "Closing the current database…");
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
            mainControls.ViewBox.SelectedIndex = 0;
            gemmaSide = 256;
            marqoThreshold = DraftReview.DefaultMarqoThreshold;
            gemmaThreshold = gemmaCustomThreshold = DraftReview.DefaultGemmaThreshold;
            gemmaCriteria = gemmaCustomCriteria = "";
            useGemma = false;
            gemmaCpuOnly = false;
            gemmaSettingsLoaded = false;
            gemmaAvailable = DraftModelWorker.GemmaAvailable();
            pageSearch = mainControls.SearchBox.Text;
            pageFolder = mainControls.FolderBox.Text;
            refresh = true;
            loadedPreferences = false;
            preferencesSignature = null;
            savedPreferences = null;
            offeredImport = false;
            options.DefaultSourceRoot = "";
            mainControls.SourceBox.Clear();
            engine = access != null ? html == null ? ReviewerEngine.OpenProtected(path, create, access) : ReviewerEngine.ImportHtmlProtected(html, path, access) : html == null ? ReviewerEngine.Open(path, create) : ReviewerEngine.ImportHtml(html, path);
            Text(mainControls.DatabaseLabel, path + (engine.DatabaseEncrypted ? " · Encrypted" : " · Not encrypted"));
            Text(mainControls.ActivityText, html != null ? "Importing HTML database…" : "Opening database…");
            Text(mainControls.PreferencesText, "Loading saved preferences…");
            UpdateControls();
        }
    }
}
