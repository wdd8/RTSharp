using Avalonia.Controls;
using Avalonia.Threading;

using MsBox.Avalonia;
using MsBox.Avalonia.Enums;

using RTSharp.Plugin;
using RTSharp.Shared.Abstractions;

using Serilog;
using Serilog.Core;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace RTSharp.Core;

public static class InstalledScriptsSync
{
    public static async Task CheckOrphans()
    {
        var owners = Plugins.LoadedPlugins
            .Select(x => x.Instance.GUID)
            .ToHashSet();

        owners.Add(Guid.Empty);

        foreach (var (serverId, daemon) in Servers.All) {
            IReadOnlyList<InstalledScript> installed;

            try {
                installed = await daemon.ListInstalledScripts();
            } catch (Exception ex) {
                Log.Logger.ForContext(Constants.SourceContextPropertyName, "Server Scripts").Error(ex, $"Could not list installed scripts on {serverId}");
                continue;
            }

            var orphans = installed.Where(x => !x.OrphanAcknowledged && !owners.Contains(x.OwnerId)).ToList();
            if (orphans.Count == 0)
                continue;

            var text = $"There are scripts installed on server {serverId}, without references to running plugin:\n\n" +
                String.Join('\n', orphans.Select(x => $"    {x.Name} ({x.Id})")) +
                "\n\nRemove them from the server?";

            string? answer = null;
            await Dispatcher.UIThread.InvokeAsync(async () => {
                answer = await MessageBoxManager.GetMessageBoxCustom(new() {
                    ContentTitle = "RT# - Server Scripts",
                    ContentMessage = text,
                    ButtonDefinitions = [
                        new MsBox.Avalonia.Models.ButtonDefinition() {
                            Name = "Yes",
                            IsDefault = false
                        },
                        new MsBox.Avalonia.Models.ButtonDefinition() {
                            Name = "No, Don't Ask Again",
                            IsDefault = false
                        },
                        // Removing scripts from the server can't be undone, so the least destructive choice is the default
                        new MsBox.Avalonia.Models.ButtonDefinition() {
                            Name = "Ignore",
                            IsDefault = true,
                            IsCancel = true
                        }
                    ],
                    Icon = Icon.Warning,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner
                }).ShowWindowDialogAsync(App.MainWindow);
            });

            foreach (var orphan in orphans) {
                try {
                    if (answer == "Yes")
                        await daemon.UninstallScript(orphan.Id);
                    else if (answer == "No, Don't Ask Again")
                        await daemon.SetOrphanAcknowledged(orphan.Id, true);
                } catch (Exception ex) {
                    Log.Logger.ForContext(Constants.SourceContextPropertyName, orphan.Name).Error(ex, $"Could not resolve orphaned script {orphan.Id} on {serverId}");
                }
            }
        }
    }
}
