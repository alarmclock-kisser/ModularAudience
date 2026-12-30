using System;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ModularAudience.Audio;
using ModularAudience.Forms.Modules.Dialogs;
using ModularAudience.Forms.Updates;
using ModularAudience.Shared;
using ModularAudience.Quantum.Extensions;

namespace ModularAudience.Forms
{
    internal static class Program
    {
        /// <summary>
        /// The main entry point for the application.
        /// </summary>
        [STAThread]
        static void Main(string[] args)
        {
            ApplicationConfiguration.Initialize();

            if (UpdateInstaller.IsHelperInvocation(args))
            {
                UpdateInstaller.RunHelper(args);
                return;
            }

            EnsureAppSettingsFile();

            // Build configuration from appsettings.json
            var configuration = new ConfigurationBuilder()
                .SetBasePath(AppDomain.CurrentDomain.BaseDirectory)
                .AddJsonFile("appsettings.json", optional: false, reloadOnChange: true)
                .Build();

            // Configure RollingFileMemoryLogger from appsettings.json
            var loggerOptions = configuration.GetSection("LoggerSettings").Get<RollingFileMemoryLoggerOptions>()
                ?? new RollingFileMemoryLoggerOptions();

            // Ensure log directory is absolute
            if (!string.IsNullOrEmpty(loggerOptions.LogDirectory) && !Path.IsPathRooted(loggerOptions.LogDirectory))
            {
                loggerOptions.LogDirectory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, loggerOptions.LogDirectory);
            }

            var logger = new RollingFileMemoryLogger(loggerOptions);
            logger.StartBackgroundWriter(CancellationToken.None);

            // Install the configured logger so all LogManager/LogCollection calls go to it.
            LogManager.Configure(logger);

            // Global exception safety net: log everything and show a copyable dialog
            // instead of letting async void handlers or stray background exceptions
            // kill the process silently.
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (_, args) => ReportUnhandledException(args.Exception, "UI thread");
            AppDomain.CurrentDomain.UnhandledException += (_, args) =>
                ReportUnhandledException(
                    args.ExceptionObject as Exception ?? new Exception(args.ExceptionObject?.ToString() ?? "Unknown failure"),
                    "AppDomain");
            TaskScheduler.UnobservedTaskException += (_, args) =>
            {
                try { LogManager.Log("Unobserved task exception:", args.Exception); } catch { }
                args.SetObserved();
            };

            // Configure services
            var services = new ServiceCollection();
            services.AddSingleton<IRollingFileMemoryLogger>(logger);
            services.AddSingleton(logger);
            services.AddQuantumPatterns();

            using var serviceProvider = services.BuildServiceProvider();

            // Persist a copy of the session log into the repository (see "SaveToRepository"
            // in appsettings.json) once the UI is done.
            void SaveSessionLog()
            {
                try
                {
                    logger.SaveToRepository();
                }
                catch { }
            }

            Application.ApplicationExit += (_, __) => SaveSessionLog();
            AppDomain.CurrentDomain.ProcessExit += (_, __) => SaveSessionLog();

            // No automatic tab order in the windows, so that the arrow keys and the tab
            // key do not change the focus to a button or a scroll bar.
            TabNavigationDisabler.Install();
            Theming.ThemeManager.Install();

            var window = new WindowMain(logger, serviceProvider);
            WindowIconManager.Apply(window);
            window.Shown += async (_, _) =>
            {
                // Capture the real WinForms context so remote certificate prompts run on the UI thread.
                LlmCertificateTrust.Initialize(SynchronizationContext.Current);
                await ApplicationUpdater.CheckAtStartupAsync(window);
            };
            Application.Run(window);
        }

        /// <summary>
        /// Logs an unhandled exception and shows a copyable dialog so nothing is lost
        /// when the app would otherwise crash silently.
        /// </summary>
        private static void ReportUnhandledException(Exception ex, string source)
        {
            try { LogManager.Log($"Unhandled exception ({source}):", ex); } catch { }

            try
            {
                MessageBox.Show(
                    ex.ToString(),
                    "ModularAudience - Unhandled Exception",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
            catch { }
        }

        private static void EnsureAppSettingsFile()
        {
            var appSettingsPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "appsettings.json");
            if (File.Exists(appSettingsPath))
            {
                return;
            }

            using var defaults = typeof(Program).Assembly.GetManifestResourceStream("ModularAudience.Forms.appsettings.json")
                ?? throw new InvalidOperationException("The embedded default appsettings.json resource is missing.");

            try
            {
                using var appSettings = new FileStream(appSettingsPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                defaults.CopyTo(appSettings);
            }
            catch (IOException) when (File.Exists(appSettingsPath))
            {
            }
        }
    }
}
