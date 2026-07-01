using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;

namespace QuickTranscribe
{
    public partial class App : System.Windows.Application
    {
        private static readonly string _mutexName = "QuickTranscribe_SingleInstance";
        private static Mutex? _mutex;

        private const int WM_COPYDATA = 0x004A;
        private const int SIGNAL_SHOW_WINDOW = 1;

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int Msg, IntPtr wParam, ref COPYDATASTRUCT lParam);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

        private struct COPYDATASTRUCT
        {
            public IntPtr dwData;
            public int cbData;
            public IntPtr lpData;
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            _mutex = new Mutex(true, _mutexName, out bool createdNew);

            if (!createdNew)
            {
                SignalExistingInstance();
                Shutdown();
                return;
            }

            bool startHidden = false;
            foreach (string arg in e.Args)
            {
                if (arg.Equals("--hidden", StringComparison.OrdinalIgnoreCase))
                {
                    startHidden = true;
                }
            }

            var mainWindow = new MainWindow();
            if (!startHidden)
            {
                mainWindow.Show();
            }
            else
            {
                var helper = new WindowInteropHelper(mainWindow);
                _ = helper.Handle;
            }

            base.OnStartup(e);
        }

        private void SignalExistingInstance()
        {
            IntPtr hWnd = FindWindow(null, "Quick Transcribe");
            if (hWnd == IntPtr.Zero) return;

            var cds = new COPYDATASTRUCT();
            cds.dwData = (IntPtr)SIGNAL_SHOW_WINDOW;
            cds.cbData = 0;
            cds.lpData = IntPtr.Zero;
            SendMessage(hWnd, WM_COPYDATA, IntPtr.Zero, ref cds);
        }

        protected override void OnExit(ExitEventArgs e)
        {
            _mutex?.Close();
            base.OnExit(e);
        }
    }
}