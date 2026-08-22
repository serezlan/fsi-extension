using Microsoft.VisualStudio;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.TextManager.Interop;
using Serilog;
using System;
using System.Collections.Generic;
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

        private readonly HashSet<ITextBuffer> _hookedBuffers = new HashSet<ITextBuffer>();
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

            // Covers the case where an interactive window frame already exists by the
            // time our package loads (e.g. it was left open from a previous session).
            TryHookExistingInteractiveWindows();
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
            if (newIsVisible)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                TryHookFrame(frame);
            }
        }

        void IVsWindowFrameEvents.OnFrameIsOnScreenChanged(IVsWindowFrame frame, bool newIsOnScreen)
        {
            if (newIsOnScreen)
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
                    Path.Combine(logDir, "log.txt"),
                    outputTemplate: "{Timestamp:HH:mm:ss.fff} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
                .CreateLogger();
        }

        private void TryHookExistingInteractiveWindows()
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var uiShell = (IVsUIShell)GetService(typeof(SVsUIShell));
            if (uiShell == null) return;

            uiShell.GetToolWindowEnum(out var enumFrames);
            var frames = new IVsWindowFrame[1];

            while (enumFrames.Next(1, frames, out uint fetched) == 0 && fetched == 1)
            {
                TryHookFrame(frames[0]);
            }
        }

        /// <summary>
        /// Returns true if the caption identifies a supported interactive window
        /// (F# Interactive or Python Interactive). Python's caption can include the
        /// selected environment name/version (e.g. "Python 3.11 (64-bit) Interactive"),
        /// so it's matched loosely rather than by a fixed prefix.
        /// </summary>
        private static bool IsSupportedInteractiveWindowCaption(string caption)
        {
            Log.Debug($"Caption '{caption}'");

            if (caption.StartsWith("F# Interactive", StringComparison.OrdinalIgnoreCase))
                return true;

            return caption.IndexOf("Python", StringComparison.OrdinalIgnoreCase) >= 0
                && caption.IndexOf("Interactive", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// Checks whether the given frame is a supported interactive window and, if so,
        /// hooks its text buffer. Returns true once a buffer is hooked (or already was).
        /// </summary>
        private bool TryHookFrame(IVsWindowFrame frame)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            frame.GetProperty((int)__VSFPROPID.VSFPROPID_Caption, out object captionObj);
            string caption = captionObj as string ?? string.Empty;
            if (!IsSupportedInteractiveWindowCaption(caption))
                return false;

            frame.GetProperty((int)__VSFPROPID.VSFPROPID_DocView, out object docView);
            if (docView == null) return false;

            if (!TryGetTextBuffer(docView, caption, out ITextBuffer buffer, out string fieldName))
                return false;

            if (_hookedBuffers.Add(buffer))
            {
                buffer.Changed += OnOutputBufferChanged;
                Log.Information("Hooked interactive window buffer via reflection (field '{Field}', caption '{Caption}').", fieldName, caption);
            }
            return true;
        }

        /// <summary>
        /// Interactive windows expose their editor surface differently depending on
        /// implementation: F# Interactive's doc-view has a private IVsTextView field,
        /// while Python Interactive (built on the shared
        /// Microsoft.VisualStudio.InteractiveWindow.Shell.VsInteractiveWindow class) has
        /// a private IWpfTextViewHost field instead. Both are tried via reflection since
        /// neither type exposes a public API for this.
        /// </summary>
        private bool TryGetTextBuffer(object docView, string caption, out ITextBuffer buffer, out string fieldName)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            buffer = null;
            fieldName = null;

            var type = docView.GetType();
            var fields = type.GetFields(BindingFlags.NonPublic | BindingFlags.Instance);

            var textViewField = fields.FirstOrDefault(f => typeof(IVsTextView).IsAssignableFrom(f.FieldType));
            if (textViewField != null)
            {
                var vsTextView = textViewField.GetValue(docView) as IVsTextView;
                if (vsTextView == null)
                {
                    Log.Warning("IVsTextView field '{Field}' was null (window '{Caption}' may not be fully initialized yet).", textViewField.Name, caption);
                    return false;
                }

                var componentModel = (IComponentModel)GetService(typeof(SComponentModel));
                var editorAdapters = componentModel.GetService<IVsEditorAdaptersFactoryService>();
                var wpfTextView = editorAdapters.GetWpfTextView(vsTextView);
                if (wpfTextView == null)
                {
                    Log.Warning("GetWpfTextView returned null for the reflected IVsTextView (caption '{Caption}').", caption);
                    return false;
                }

                buffer = wpfTextView.TextBuffer;
                fieldName = textViewField.Name;
                return true;
            }

            var textViewHostField = fields.FirstOrDefault(f => typeof(IWpfTextViewHost).IsAssignableFrom(f.FieldType));
            if (textViewHostField != null)
            {
                var textViewHost = textViewHostField.GetValue(docView) as IWpfTextViewHost;
                if (textViewHost?.TextView == null)
                {
                    Log.Warning("IWpfTextViewHost field '{Field}' was null (window '{Caption}' may not be fully initialized yet).", textViewHostField.Name, caption);
                    return false;
                }

                buffer = textViewHost.TextView.TextBuffer;
                fieldName = textViewHostField.Name;
                return true;
            }

            Log.Warning("No IVsTextView- or IWpfTextViewHost-typed field found on {Type} ({Caption}).", type.FullName, caption);
            return false;
        }

        private void OnOutputBufferChanged(object sender, TextContentChangedEventArgs e)
        {
            foreach (var change in e.Changes)
            {
                if (!string.IsNullOrEmpty(change.NewText))
                {
                    Log.Debug("[INTERACTIVE OUTPUT] " + change.NewText);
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
                foreach (var buffer in _hookedBuffers)
                    buffer.Changed -= OnOutputBufferChanged;
                _hookedBuffers.Clear();
            }
            base.Dispose(disposing);
        }
    }
}