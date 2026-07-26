using Microsoft.VisualStudio;
        using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.InteractiveWindow.Shell;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.TextManager.Interop;
using Serilog;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using Task = System.Threading.Tasks.Task;

namespace FsiOutputCapture
{

    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
    [Guid("cc91d0e8-026e-447b-8f1e-41204501f484")]
    [ProvideAutoLoad(VSConstants.UICONTEXT.SolutionExists_string, PackageAutoLoadFlags.BackgroundLoad)]
    public sealed class FsiOutputCapturePackage : AsyncPackage
    {
        public const string PackageGuidString = "REPLACE-WITH-YOUR-GUID";

        static FsiOutputCapturePackage()
        {
            AppDomain.CurrentDomain.AssemblyResolve += OnAssemblyResolve;
        }

        private static Assembly OnAssemblyResolve(object sender, ResolveEventArgs args)
        {
            var requestedName = new AssemblyName(args.Name).Name;
            string extensionFolder = Path.GetDirectoryName(typeof(FsiOutputCapturePackage).Assembly.Location);
            string candidatePath = Path.Combine(extensionFolder, requestedName + ".dll");

            if (File.Exists(candidatePath))
            {
                return Assembly.LoadFrom(candidatePath);
            }

            return null; // let normal probing continue / fail as before
        }

        [DllImport("nvdaControllerClient.dll", CharSet = CharSet.Unicode)]
        private static extern int nvdaController_speakText(string text);

        private ITextBuffer _hookedBuffer;
        private Timer _pollTimer;

        protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            try
            {
                InitializeLogging();
                Log.Information("FsiOutputCapture package initializing.");
                NativeLibraryLoader.EnsureNvdaClientLoaded();
                int result = nvdaController_speakText("Edhoari setiyoso");
            }
            catch (Exception ex)
            {
                const string filePath = @"C:\temp\alpha.txt";
                if (File.Exists(filePath))
                    File.Delete(filePath);

                var sb = new System.Text.StringBuilder();
                sb.AppendLine(System.Reflection.Assembly.GetExecutingAssembly().Location);
                sb.Append(ex.ToString());

                File.WriteAllText(filePath, sb.ToString());
                throw;

            }


            // FSI's window is created lazily (only once the user opens it),
            // so we poll lightly until we find it, then stop polling once hooked.
            _pollTimer = new Timer(_ =>
            {
                JoinableTaskFactory.Run(async () =>
                {
                    await JoinableTaskFactory.SwitchToMainThreadAsync();
                    TryHookFsiWindow();

                });
            }, null, TimeSpan.Zero, TimeSpan.FromSeconds(2));
        }

        private static void InitializeLogging()
        {
            string logDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FsiOutputCapture", "logs");
            logDir = @"C:\temp\log";
            Directory.CreateDirectory(logDir);

            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Debug()
                .WriteTo.File(
                    Path.Combine(logDir, "fsi-capture-.log"),
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: 14,
                    outputTemplate: "{Timestamp:HH:mm:ss.fff} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
                .CreateLogger();
        }

        private void TryHookFsiWindow()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (_hookedBuffer != null) return;

            var uiShell = (IVsUIShell)GetService(typeof(SVsUIShell));
            if (uiShell == null) return;

            uiShell.GetToolWindowEnum(out var enumFrames);
            var frames = new IVsWindowFrame[1];

            while (enumFrames.Next(1, frames, out uint fetched) == 0 && fetched == 1)
            {
                var frame = frames[0];
                frame.GetProperty((int)__VSFPROPID.VSFPROPID_Caption, out object captionObj);
                string caption = captionObj as string ?? string.Empty;
                if (!caption.StartsWith("F# Interactive", StringComparison.OrdinalIgnoreCase))
                    continue;

                frame.GetProperty((int)__VSFPROPID.VSFPROPID_DocView, out object docView);
                if (docView == null) break;

                var type = docView.GetType();
                var textViewField = type
                    .GetFields(BindingFlags.NonPublic | BindingFlags.Instance)
                    .FirstOrDefault(f => typeof(IVsTextView).IsAssignableFrom(f.FieldType));

                if (textViewField == null)
                {
                    Log.Warning("No IVsTextView-typed field found on {Type}.", type.FullName);
                    break;
                }

                var vsTextView = textViewField.GetValue(docView) as IVsTextView;
                if (vsTextView == null)
                {
                    Log.Warning("IVsTextView field '{Field}' was null (window may not be fully initialized yet).", textViewField.Name);
                    break;
                }

                var componentModel = (IComponentModel)GetService(typeof(SComponentModel));
                var editorAdapters = componentModel.GetService<IVsEditorAdaptersFactoryService>();
                var wpfTextView = editorAdapters.GetWpfTextView(vsTextView);

                if (wpfTextView != null)
                {
                    _hookedBuffer = wpfTextView.TextBuffer;
                    _hookedBuffer.Changed += OnOutputBufferChanged;
                    Log.Information("Hooked FSI buffer via reflection (field '{Field}').", textViewField.Name);
                }
                else
                {
                    Log.Warning("GetWpfTextView returned null for the reflected IVsTextView.");
                }

                break;
            }
        }
        
        private void OnOutputBufferChanged(object sender, TextContentChangedEventArgs e)
        {
            foreach (var change in e.Changes)
            {
                if (!string.IsNullOrEmpty(change.NewText))
                    Log.Information("[FSI OUTPUT] " + change.NewText);
                nvdaController_speakText(change.NewText);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _pollTimer?.Dispose();
                if (_hookedBuffer != null)
                    _hookedBuffer.Changed -= OnOutputBufferChanged;
            }
            base.Dispose(disposing);
        }
    }
}