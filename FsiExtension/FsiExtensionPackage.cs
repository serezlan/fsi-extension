using Microsoft.VisualStudio;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.TextManager.Interop;
using Serilog;
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using Task = System.Threading.Tasks.Task;

namespace FsiOutputCapture
{

    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
    [Guid(PackageGuidString)]
    [ProvideAutoLoad(VSConstants.UICONTEXT.SolutionExists_string, PackageAutoLoadFlags.BackgroundLoad)]
    public sealed class FsiOutputCapturePackage : AsyncPackage, IVsWindowFrameEvents
    {
        public const string PackageGuidString = "cc91d0e8-026e-447b-8f1e-41204501f484";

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
        private uint _frameEventsCookie;
        private IVsUIShell7 _uiShell7;

        protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);

            InitializeLogging();
            Log.Information("FsiOutputCapture package initializing.");
            NativeLibraryLoader.EnsureNvdaClientLoaded();

            // FSI's window is created lazily (only once the user opens it). Rather than
            // polling, subscribe to frame-creation events and hook it the moment it appears.
            _uiShell7 = (IVsUIShell7)GetService(typeof(SVsUIShell));
            if (_uiShell7 != null)
            {
                _frameEventsCookie = _uiShell7.AdviseWindowFrameEvents(this);
            }

            // Covers the case where FSI's window frame already exists by the time our
            // package loads (e.g. it was left open from a previous session).
            TryHookExistingFsiWindow();
        }

        void IVsWindowFrameEvents.OnFrameCreated(IVsWindowFrame frame)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            TryHookFrame(frame);
        }

        void IVsWindowFrameEvents.OnFrameDestroyed(IVsWindowFrame frame) { }

        void IVsWindowFrameEvents.OnFrameIsVisibleChanged(IVsWindowFrame frame, bool newIsVisible)
        {
            // DocView may not have been populated yet when OnFrameCreated fired;
            // becoming visible is a good second chance to grab it.
            if (newIsVisible && _hookedBuffer == null)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                TryHookFrame(frame);
            }
        }

        void IVsWindowFrameEvents.OnFrameIsOnScreenChanged(IVsWindowFrame frame, bool newIsOnScreen)
        {
            if (newIsOnScreen && _hookedBuffer == null)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                TryHookFrame(frame);
            }
        }

        void IVsWindowFrameEvents.OnActiveFrameChanged(IVsWindowFrame oldFrame, IVsWindowFrame newFrame) { }

        private static void InitializeLogging()
        {
            string logDir = Path.Combine(
                Path.GetTempPath(),
                "FsiOutputCapture", "logs");
            Directory.CreateDirectory(logDir);

            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Information()
                .WriteTo.File(
                    Path.Combine(logDir, "fsi-capture-.log"),
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: 14,
                    outputTemplate: "{Timestamp:HH:mm:ss.fff} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
                .CreateLogger();
        }

        private void TryHookExistingFsiWindow()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (_hookedBuffer != null) return;

            var uiShell = (IVsUIShell)GetService(typeof(SVsUIShell));
            if (uiShell == null) return;

            uiShell.GetToolWindowEnum(out var enumFrames);
            var frames = new IVsWindowFrame[1];

            while (enumFrames.Next(1, frames, out uint fetched) == 0 && fetched == 1)
            {
                if (TryHookFrame(frames[0]))
                    break;
            }
        }

        /// <summary>
        /// Checks whether the given frame is the F# Interactive window and, if so,
        /// hooks its text buffer. Returns true once a buffer is hooked (or already was).
        /// </summary>
        private bool TryHookFrame(IVsWindowFrame frame)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (_hookedBuffer != null) return true;

            frame.GetProperty((int)__VSFPROPID.VSFPROPID_Caption, out object captionObj);
            string caption = captionObj as string ?? string.Empty;
            if (!caption.StartsWith("F# Interactive", StringComparison.OrdinalIgnoreCase))
                return false;

            frame.GetProperty((int)__VSFPROPID.VSFPROPID_DocView, out object docView);
            if (docView == null) return false;

            var type = docView.GetType();
            var textViewField = type
                .GetFields(BindingFlags.NonPublic | BindingFlags.Instance)
                .FirstOrDefault(f => typeof(IVsTextView).IsAssignableFrom(f.FieldType));

            if (textViewField == null)
            {
                Log.Warning("No IVsTextView-typed field found on {Type}.", type.FullName);
                return false;
            }

            var vsTextView = textViewField.GetValue(docView) as IVsTextView;
            if (vsTextView == null)
            {
                Log.Warning("IVsTextView field '{Field}' was null (window may not be fully initialized yet).", textViewField.Name);
                return false;
            }

            var componentModel = (IComponentModel)GetService(typeof(SComponentModel));
            var editorAdapters = componentModel.GetService<IVsEditorAdaptersFactoryService>();
            var wpfTextView = editorAdapters.GetWpfTextView(vsTextView);

            if (wpfTextView != null)
            {
                _hookedBuffer = wpfTextView.TextBuffer;
                _hookedBuffer.Changed += OnOutputBufferChanged;
                Log.Information("Hooked FSI buffer via reflection (field '{Field}').", textViewField.Name);
                return true;
            }

            Log.Warning("GetWpfTextView returned null for the reflected IVsTextView.");
            return false;
        }

        private void OnOutputBufferChanged(object sender, TextContentChangedEventArgs e)
        {
            foreach (var change in e.Changes)
            {
                if (!string.IsNullOrEmpty(change.NewText))
                {
                    Log.Debug("[FSI OUTPUT] " + change.NewText);
                    nvdaController_speakText(change.NewText);
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_uiShell7 != null && _frameEventsCookie != 0)
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    _uiShell7.UnadviseWindowFrameEvents(_frameEventsCookie);
                }
                if (_hookedBuffer != null)
                    _hookedBuffer.Changed -= OnOutputBufferChanged;
            }
            base.Dispose(disposing);
        }
    }
}