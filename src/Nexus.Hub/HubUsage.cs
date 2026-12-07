using System.IO;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Nexus.Contracts;
using Nexus.Hub.Core;
using Nexus.Hub.Core.Usage;

namespace Nexus.Hub;

/// <summary>
/// Usage tracking in the hub: every button and menu click (by its label), the hub's start and stop, the copy of the
/// journals to the team folder every 15 minutes, and the usage report.
/// </summary>
internal static class HubUsage
{
    private static UsageJournal? _journal;
    private static DispatcherTimer? _sync;

    public static UsageJournal? Journal => _journal;

    public static void Start()
    {
        try
        {
            _journal = new UsageJournal("hub", "Nexus hub", typeof(HubUsage).Assembly.GetName().Version?.ToString(3));
            if (!_journal.Enabled) return;
            _journal.Record(UsageKinds.Session, "start", UsageOrigins.Hub);
            EventManager.RegisterClassHandler(typeof(ButtonBase), ButtonBase.ClickEvent, new RoutedEventHandler(OnClick), handledEventsToo: true);
            EventManager.RegisterClassHandler(typeof(MenuItem), MenuItem.ClickEvent, new RoutedEventHandler(OnClick), handledEventsToo: true);
            _sync = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMinutes(15) };
            _sync.Tick += (_, _) => SyncInBackground();
            _sync.Start();
            SyncInBackground(prune: true);
        }
        catch (Exception ex)
        {
            HubLog.Warn("Usage tracking could not start.", ex);
        }
    }

    public static void Stop()
    {
        try
        {
            _sync?.Stop();
            _journal?.Record(UsageKinds.Session, "stop", UsageOrigins.Hub);
            _journal?.Dispose();
            var settings = _journal?.Settings;
            if (settings?.ShareFolder is { Length: > 0 } share)
                Task.Run(() => UsageShare.Sync(UsageFiles.Directory, share)).Wait(TimeSpan.FromSeconds(3));
        }
        catch { /* exiting */ }
    }

    private static void OnClick(object sender, RoutedEventArgs e)
    {
        // A click bubbles through nested buttons: count the one clicked.
        if (_journal is null || !ReferenceEquals(sender, e.OriginalSource)) return;
        try
        {
            if (sender is MenuItem { HasItems: true }) return; // opening a submenu
            string? label = Label(sender as FrameworkElement);
            if (string.IsNullOrWhiteSpace(label)) return;
            var window = Window.GetWindow(sender as DependencyObject ?? new DependencyObject());
            _journal.Record(new UsageEvent
            {
                Kind = UsageKinds.Command,
                Name = label!,
                Origin = UsageOrigins.Hub,
                Data = window is null ? null : new Dictionary<string, string> { ["window"] = window.GetType().Name },
            });
        }
        catch { /* only for usage */ }
    }

    private static string? Label(FrameworkElement? element)
    {
        if (element is null) return null;
        string? label = AutomationProperties.GetName(element);
        if (string.IsNullOrWhiteSpace(label))
            label = element switch
            {
                MenuItem m => m.Header as string,
                ContentControl c => c.Content as string ?? (c.Content as TextBlock)?.Text,
                _ => null,
            };
        if (string.IsNullOrWhiteSpace(label)) label = element.ToolTip as string;
        if (string.IsNullOrWhiteSpace(label)) label = string.IsNullOrEmpty(element.Name) ? null : element.Name;
        if (label is null) return null;
        label = label.Replace("_", "").Replace("…", "").Replace("\n", " ").Trim();
        return label.Length > 60 ? label.Substring(0, 60) : label;
    }

    private static void SyncInBackground(bool prune = false)
    {
        var settings = _journal?.Settings;
        if (settings is null) return;
        Task.Run(() =>
        {
            try
            {
                _journal?.Flush();
                if (prune) UsageFiles.Prune(UsageFiles.Directory, settings.RetentionDays);
                if (settings.ShareFolder is { Length: > 0 } share)
                {
                    int n = UsageShare.Sync(UsageFiles.Directory, share);
                    if (n > 0) HubLog.Info($"Usage: copied {n} journal file(s) to the team folder.");
                }
            }
            catch (Exception ex)
            {
                HubLog.Warn("Usage: could not copy the journals to the team folder (tried again in 15 minutes).", ex);
            }
        });
    }

    /// <summary>Build the report for this computer (or the team folder) and open it in the browser.</summary>
    public static string OpenReport(bool team, DateTime? fromLocal = null)
    {
        _journal?.Flush();
        var settings = _journal?.Settings ?? UsageSettings.Load();
        string folder = team && settings.ShareFolder is { Length: > 0 } share ? share : UsageFiles.Directory;
        var options = new UsageReportOptions
        {
            FromLocal = fromLocal,
            Idle = TimeSpan.FromMinutes(Math.Max(1, settings.IdleMinutes)),
        };
        var events = UsageFiles.Read(UsageFiles.JournalFiles(folder, options.FromLocal)).ToList();
        var report = UsageReport.Build(events, options);
        Directory.CreateDirectory(NexusPaths.ExportsDir);
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmm");
        string html = Path.Combine(NexusPaths.ExportsDir, $"usage-{(team ? "team" : "mine")}-{stamp}.html");
        File.WriteAllText(html, UsageReportHtml.Render(report, team ? "Nexus usage and productivity — team" : "Nexus usage and productivity"));
        UsageCsv.Write(events, Path.ChangeExtension(html, ".csv"));
        Process.Start(new ProcessStartInfo(html) { UseShellExecute = true });
        return html;
    }
}
