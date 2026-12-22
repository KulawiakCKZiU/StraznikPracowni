using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;

namespace StraznikPracowni
{
    /// <summary>
    /// Upuszczanie plików z Eksploratora na okno programu działającego jako administrator.
    /// Zwykłe przeciąganie WPF (OLE) między procesami o różnych uprawnieniach Windows blokuje (UIPI) –
    /// kursor pokazuje „zakaz”. Starszy komunikat WM_DROPFILES można świadomie przepuścić filtrem okna:
    /// okno dostaje wtedy tylko listę ścieżek upuszczonych plików i folderów.
    /// </summary>
    internal static class FileDrop
    {
        private const int WM_DROPFILES = 0x0233, WM_COPYDATA = 0x004A, WM_COPYGLOBALDATA = 0x0049;
        private const uint MSGFLT_ALLOW = 1;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, int msg, uint action, IntPtr info);

        [DllImport("shell32.dll")]
        private static extern void DragAcceptFiles(IntPtr hwnd, bool accept);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern uint DragQueryFile(IntPtr hDrop, uint index, StringBuilder file, uint size);

        [DllImport("shell32.dll")]
        private static extern void DragFinish(IntPtr hDrop);

        [DllImport("ole32.dll")]
        private static extern int RevokeDragDrop(IntPtr hwnd);

        /// <summary>Po upuszczeniu plików na okno wywołuje <paramref name="onDrop"/> z ich pełnymi ścieżkami.</summary>
        public static void Enable(Window window, Action<string[]> onDrop)
        {
            window.SourceInitialized += (s, e) =>
            {
                var source = (HwndSource)PresentationSource.FromVisual(window);
                IntPtr hwnd = source.Handle;
                // WPF rejestruje okno jako cel przeciągania OLE – a ten ma pierwszeństwo przed WM_DROPFILES.
                RevokeDragDrop(hwnd);
                ChangeWindowMessageFilterEx(hwnd, WM_DROPFILES, MSGFLT_ALLOW, IntPtr.Zero);
                ChangeWindowMessageFilterEx(hwnd, WM_COPYDATA, MSGFLT_ALLOW, IntPtr.Zero);
                ChangeWindowMessageFilterEx(hwnd, WM_COPYGLOBALDATA, MSGFLT_ALLOW, IntPtr.Zero);
                DragAcceptFiles(hwnd, true);
                source.AddHook((IntPtr h, int msg, IntPtr wp, IntPtr lp, ref bool handled) =>
                {
                    if (msg != WM_DROPFILES) return IntPtr.Zero;
                    handled = true;
                    string[] paths;
                    try
                    {
                        uint count = DragQueryFile(wp, 0xFFFFFFFF, null, 0);
                        paths = new string[count];
                        for (uint i = 0; i < count; i++)
                        {
                            var sb = new StringBuilder((int)DragQueryFile(wp, i, null, 0) + 1);
                            DragQueryFile(wp, i, sb, (uint)sb.Capacity);
                            paths[i] = sb.ToString();
                        }
                    }
                    finally { DragFinish(wp); }
                    if (paths.Length > 0) onDrop(paths);
                    return IntPtr.Zero;
                });
            };
        }
    }
}
