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
            mainControls.ShutdownPanel.Visibility = Visibility.Visible;
            loader.CloseAsync();
            galleryAnimationTimer.Stop();
            galleryAnimations.CloseAsync();
            StopStegoPackage();
            ResetPanePreview();
            paneLoader.CloseAsync();
            if (switchingCatalog)
            {
                waitingOnClosePreference = true;
                Text(mainControls.ShutdownStage, "Waiting for the pending preference save…");
            }
            else
                SaveBeforeClose();
        }

        void SaveBeforeClose()
        {
            mainControls.ShutdownRetryButton.Visibility = mainControls.ShutdownKeepSavedButton.Visibility = Visibility.Collapsed;
            Text(mainControls.ShutdownStage, "Saving preferences and closing the database…");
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
            Text(mainControls.ShutdownStage, "Preferences could not be saved. " + error);
            mainControls.ShutdownRetryButton.Visibility = mainControls.ShutdownKeepSavedButton.Visibility = Visibility.Visible;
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
                    Text(mainControls.ShutdownStage, engine.CloseStage);
                return;
            }

            if (!loader.Closed)
            {
                Text(mainControls.ShutdownStage, "Database closed. Stopping preview workers…");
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
                    Text(mainControls.ShutdownStage, "Database closed. Committed work is saved.");
                    mainControls.ShutdownProgress.IsIndeterminate = false;
                    mainControls.ShutdownProgress.Value = 100;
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
