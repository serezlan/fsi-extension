using System;
using System.Runtime.InteropServices;

    namespace FsiOutputCapture
{
    /// <summary>
    /// Thin wrapper over NVDA's official "Controller Client" API.
    /// This is the same mechanism apps like TWBlue use to make NVDA speak
    /// arbitrary text on demand, independent of screen focus.
    ///
    /// Requires nvdaControllerClient.dll (matching this app's bitness) to sit
    /// next to the exe. Download from the NVDA repo - see README.md.
    /// </summary>
    internal static class NvdaController
    {
        // All nvdaController_* functions return 0 on success.
        [DllImport("nvdaControllerClient.dll", CharSet = CharSet.Unicode)]
        private static extern int nvdaController_testIfRunning();

        [DllImport("nvdaControllerClient.dll", CharSet = CharSet.Unicode)]
        private static extern int nvdaController_speakText(string text);

        [DllImport("nvdaControllerClient.dll")]
        private static extern int nvdaController_cancelSpeech();

        public static bool IsRunning()
        {
            try
            {
                return nvdaController_testIfRunning() == 0;
            }
            catch (DllNotFoundException)
            {
                return false;
            }
        }

        public static void Speak(string text, bool interrupt = true)
        {
            if (string.IsNullOrWhiteSpace(text)) return;

            try
            {
                if (interrupt)
                    nvdaController_cancelSpeech();

                nvdaController_speakText(text);
            }
            catch (DllNotFoundException)
            {
                // Swallow here; caller already gets a startup warning if the dll is missing.
            }
        }
    }
}
