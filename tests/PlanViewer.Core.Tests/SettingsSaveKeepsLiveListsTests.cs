using System;
using System.IO;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading; // Dispatcher.UIThread.RunJobs, see HeadlessUi's class doc for why
using PlanViewer.App.Dialogs;
using PlanViewer.App.Services;

namespace PlanViewer.Core.Tests;

/// <summary>
/// The Settings window holds a copy of the app settings from the moment it opens. The app goes on
/// changing the recent plans and the open tabs while the dialog is up (a plan handed over by a
/// second launch, a detached window that closes). Save must not put the old copy of those two
/// lists back on disk.
///
/// <para>Shares a collection with the other tests that write the redirected settings file.</para>
/// </summary>
[Collection("SettingsFileStore serial")]
public class SettingsSaveKeepsLiveListsTests
{
    [Fact]
    public void Save_KeepsTheRecentPlansAndOpenTabsThatChangedWhileTheWindowWasOpen()
    {
        AppSettingsService.RedirectStorageForTestHost(HeadlessUi.SettingsRedirectRoot);
        var plans = Path.Combine(Path.GetTempPath(), "planview-settings-live");
        var before = Path.Combine(plans, "before.sqlplan");
        var handedOver = Path.Combine(plans, "handed-over.sqlplan");

        // As the app does at its start. A recent plan another test left in the shared file is then
        // one this process took out, not one that another instance added.
        AppSettingsService.Load();
        var live = new AppSettings { RecentPlans = [before], OpenTabs = [before] };
        AppSettingsService.Save(live);

        try
        {
            HeadlessUi.Run(() =>
            {
                var window = new SettingsWindow(live);
                window.Show();
                Dispatcher.UIThread.RunJobs();

                // What a second launch does while the dialog is open: the main window's own settings object changes and is saved.
                live.RecentPlans.Insert(0, handedOver);
                live.OpenTabs.Add(handedOver);
                AppSettingsService.Save(live);

                window.FindControl<Button>("SaveButton")!
                      .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
            });

            // Read the file the way the next start does.
            AppSettingsService.Invalidate();
            var saved = AppSettingsService.Load();

            Assert.Equal([handedOver, before], saved.RecentPlans);
            Assert.Equal([before, handedOver], saved.OpenTabs);
        }
        finally
        {
            AppSettingsService.RedirectStorageForTestHost(HeadlessUi.SettingsRedirectRoot);
        }
    }
}
