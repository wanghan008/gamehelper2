// <copyright file="Program.cs" company="None">
// Copyright (c) None. All rights reserved.
// </copyright>

namespace GameHelper
{
    using System;
    using System.IO;
    using System.Threading.Tasks;
    using Utils;
    using Plugin;
    using Settings;

    /// <summary>
    ///     Class executed when the application starts.
    /// </summary>
    internal class Program
    {
        /// <summary>
        ///     function executed when the application starts.
        /// </summary>
        private static Task Main(string[] args)
        {
            if (args is ["--pack-plugin", var inputs])
            {
                try
                {
                    Plugin.PluginBuilder.Build(inputs);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"Plugin packaging failed: {ex.Message}");
                    Environment.ExitCode = 1;
                }

                return Task.CompletedTask;
            }

            if (args is ["--gh-worker", var parent, var operation] && int.TryParse(parent, out var pid))
            {
                return Updates.UpdateWorker.Run(pid, operation == "restore");
            }

            return StartAsync();
        }

        private static async Task StartAsync()
        {
            try
            {
                if (await Updates.UpdateWorker.Startup())
                {
                    return;
                }
            }
            catch (Exception)
            {
                Updates.UpdateWorker.Notice = Updates.UpdateNotice.Failed;
            }

#if LOCAL_UPDATE_TEST
            if (await Settings.SettingsWindow.RunLocalTest())
            {
                return;
            }
#endif
            await RunOverlayAsync();
        }

        private static async Task RunOverlayAsync()
        {
            // A failed cloud restore must never prevent the application from starting.
            try
            {
                PersonalConfigSyncService.ApplyPendingRestoreBeforeStartup();
            }
            catch (Exception ex)
            {
                try
                {
                    File.AppendAllText("Error.log",
                        $"{DateTime.Now:g} Personal config restore failed; startup will continue:\\r\\n{ex}\\r\\n{new string('-', 30)}\\r\\n");
                }
                catch (Exception logError)
                {
                    Console.Error.WriteLine($"Could not write restore failure to Error.log: {logError.Message}");
                }
            }

            AppDomain.CurrentDomain.UnhandledException += (sender, exceptionArgs) =>
            {
                var errorText = "Program exited with message:\n " + exceptionArgs.ExceptionObject;
                File.AppendAllText("Error.log", $"{DateTime.Now:g} {errorText}\r\n{new string('-', 30)}\r\n");

                // Do NOT call Environment.Exit — it skips `using` Dispose and leaks
                // the SafeMemoryHandle (audit F-061). The runtime will terminate
                // the process naturally because IsTerminating == true for unhandled
                // exceptions on the main thread.
            };

            using (Core.Overlay = new GameOverlay(MiscHelper.GenerateRandomString()))
            {
                await Core.Overlay.Run();

                // Persist settings before creating the remote snapshot. Keep the network
                // operation outside Dispose so shutdown can await it with a bounded timeout.
                JsonHelper.SafeToFile(Core.GHSettings, State.CoreSettingFile);
                PManager.SaveAllSettingsNow();
                await PersonalConfigSyncService.BackupOnExitAsync();
            }
        }
    }
}
