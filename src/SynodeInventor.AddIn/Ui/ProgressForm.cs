using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Synode.Inventor.AddIn.SynodeApi;

namespace Synode.Inventor.AddIn.Ui
{
    /// <summary>
    /// Small progress dialog (label, animated progress bar, Cancel) shown while the add-in waits for the browser login
    /// or uploads. The dialog runs on its own UI thread, so its animation keeps moving while the Inventor thread is busy;
    /// the Inventor window is disabled meanwhile (as for a modal dialog). Exceptions of the work (or
    /// OperationCanceledException) are rethrown on the calling (Inventor) thread.
    /// </summary>
    internal sealed class ProgressForm : Form
    {
        private readonly Label _label;
        private readonly SynodeProgressBar _bar;
        private readonly Button _cancelButton;
        private readonly System.Windows.Forms.Timer _timer;
        private readonly CancellationTokenSource _cancel = new CancellationTokenSource();
        private readonly object _sync = new object();
        private string _message;
        private int _percent = -1;
        private bool _finished;

        private ProgressForm(string title, string message, IntPtr owner)
        {
            _message = message;
            Text = title;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            ClientSize = new Size(440, 140);
            Font = SystemFonts.MessageBoxFont;
            // No cross-thread owner (it would make this thread wait for the busy Inventor thread):
            // the dialog stays on top and is centred on the Inventor window instead.
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            Location = CenteredOn(owner, Size);

            _label = new Label { Left = 12, Top = 12, Width = 416, Height = 54, Text = message, AutoEllipsis = true };
            _bar = new SynodeProgressBar { Left = 12, Top = 72, Width = 416, Height = 20 };
            _cancelButton = new Button { Text = "Cancel", Width = 90, Height = 28, Left = 338, Top = 102 };
            _cancelButton.Click += (sender, e) => RequestCancel();
            CancelButton = _cancelButton;
            Controls.Add(_label);
            Controls.Add(_bar);
            Controls.Add(_cancelButton);

            _timer = new System.Windows.Forms.Timer { Interval = 100 };
            _timer.Tick += (sender, e) => UpdateStatus();
        }

        /// <summary>Runs <paramref name="work"/> on a background thread behind the progress dialog.</summary>
        public static void Run(IntPtr owner, string title, string message, Action<ProgressCallback, CancellationToken> work)
        {
            RunStaged<object?>(owner, title, message, null, (progress, cancel) => { }, (progress, cancel) =>
            {
                work(progress, cancel);
                return null;
            });
        }

        /// <summary>
        /// Runs <paramref name="mainThreadStep"/> on the calling (Inventor) thread - it may call the Inventor API,
        /// e.g. the GLB export - and then <paramref name="work"/> on a background thread, behind one progress dialog.
        /// Cancel during the Inventor step takes effect when the step returns (a COM export cannot be interrupted).
        /// <paramref name="doneMessage"/>, if any, is shown briefly at 100% after a successful run.
        /// </summary>
        public static T RunStaged<T>(IntPtr owner, string title, string message, string? doneMessage,
            Action<ProgressCallback, CancellationToken> mainThreadStep, Func<ProgressCallback, CancellationToken, T> work)
        {
            ProgressForm? form = null;
            Exception? formError = null;
            using var shown = new ManualResetEventSlim(false);
            using var closed = new ManualResetEventSlim(false);
            var uiThread = new Thread(() =>
            {
                try
                {
                    form = new ProgressForm(title, message, owner);
                    form.Shown += (sender, e) =>
                    {
                        form._timer.Start();
                        shown.Set();
                    };
                    form.ShowDialog();
                    form.Dispose(); // on the thread that created it
                }
                catch (Exception ex)
                {
                    formError = ex;
                }
                finally
                {
                    shown.Set();
                    closed.Set();
                }
            })
            {
                IsBackground = true,
                Name = "SynodeProgress"
            };
            uiThread.SetApartmentState(ApartmentState.STA);
            uiThread.Start();
            shown.Wait(10000);
            if (form == null || formError != null)
            {
                throw new InvalidOperationException("The progress dialog could not be shown.", formError);
            }

            ProgressCallback progress = form.Report;
            CancellationToken cancel = form._cancel.Token;
            bool ownerWasDisabled = owner != IntPtr.Zero && EnableWindow(owner, false);
            try
            {
                mainThreadStep(progress, cancel);
                cancel.ThrowIfCancellationRequested();
                Task<T> task = Task.Run(() => work(progress, cancel));
                // Keep the (disabled) Inventor window painting while the worker runs.
                while (!((IAsyncResult)task).AsyncWaitHandle.WaitOne(20))
                {
                    Application.DoEvents();
                }
                T result = task.GetAwaiter().GetResult(); // rethrows the work's exception unchanged
                if (!string.IsNullOrEmpty(doneMessage))
                {
                    progress(100, doneMessage);
                    DateTime until = DateTime.UtcNow.AddMilliseconds(900);
                    while (DateTime.UtcNow < until)
                    {
                        Application.DoEvents();
                        Thread.Sleep(20);
                    }
                }
                return result;
            }
            finally
            {
                lock (form._sync)
                {
                    form._finished = true; // the dialog's timer closes it
                }
                closed.Wait(5000);
                if (owner != IntPtr.Zero && !ownerWasDisabled)
                {
                    EnableWindow(owner, true);
                    SetForegroundWindow(owner);
                }
            }
        }

        private void Report(int percent, string text)
        {
            lock (_sync)
            {
                _percent = percent;
                if (text != null && !_cancel.IsCancellationRequested)
                {
                    _message = text;
                }
            }
        }

        private static Point CenteredOn(IntPtr owner, Size size)
        {
            Rectangle area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1024, 768);
            if (owner != IntPtr.Zero && GetWindowRect(owner, out RECT rect) && rect.Right > rect.Left)
            {
                area = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
            }
            var location = new Point(area.Left + (area.Width - size.Width) / 2, area.Top + (area.Height - size.Height) / 2);
            Rectangle screen = Screen.FromRectangle(area).WorkingArea;
            location.X = Math.Max(screen.Left, Math.Min(location.X, screen.Right - size.Width));
            location.Y = Math.Max(screen.Top, Math.Min(location.Y, screen.Bottom - size.Height));
            return location;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnableWindow(IntPtr hWnd, [MarshalAs(UnmanagedType.Bool)] bool enable);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        private void RequestCancel()
        {
            if (!_cancel.IsCancellationRequested)
            {
                _cancel.Cancel();
                _cancelButton.Enabled = false;
                lock (_sync)
                {
                    _message = "Cancelling...";
                }
                UpdateStatus();
            }
        }

        private void UpdateStatus()
        {
            string message;
            int percent;
            bool finished;
            lock (_sync)
            {
                message = _message;
                percent = _percent;
                finished = _finished;
            }
            if (finished)
            {
                _timer.Stop();
                DialogResult = DialogResult.OK; // closes the modal dialog
                return;
            }
            if (_label.Text != message)
            {
                _label.Text = message;
            }
            _bar.Value = percent; // negative = marquee
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            bool finished;
            lock (_sync)
            {
                finished = _finished;
            }
            if (!finished)
            {
                // Closing the window (X / Esc) cancels the work; the dialog closes when the work has stopped.
                e.Cancel = true;
                RequestCancel();
            }
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _timer.Dispose();
                _cancel.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
