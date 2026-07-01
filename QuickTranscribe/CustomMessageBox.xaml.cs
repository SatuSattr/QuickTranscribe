using System;
using System.Windows;
using System.Windows.Input;

namespace QuickTranscribe
{
    public partial class CustomMessageBox : Window
    {
        private CustomMessageBox(string message, string title, bool isError = true)
        {
            InitializeComponent();
            MessageTextBox.Text = message;
            TitleLabel.Text = title.ToUpper();
            
            if (!isError)
            {
                TitleLabel.Foreground = System.Windows.Media.Brushes.White;
            }
        }

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Left)
            {
                this.DragMove();
            }
        }

        private void OkButton_Click(object sender, RoutedEventArgs e)
        {
            this.Close();
        }

        private void CopyButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                System.Windows.Clipboard.SetText(MessageTextBox.Text);
                CopyButton.Content = "Copied!";
                
                var timer = new System.Windows.Threading.DispatcherTimer();
                timer.Interval = TimeSpan.FromSeconds(2);
                timer.Tick += (s, ev) =>
                {
                    CopyButton.Content = "Copy Output";
                    timer.Stop();
                };
                timer.Start();
            }
            catch
            {
                CopyButton.Content = "Failed to copy";
            }
        }

        public static void Show(string message, string title = "Error", bool isError = true)
        {
            // Thread-safe invocation on the UI Dispatcher
            System.Windows.Application.Current.Dispatcher.Invoke(() =>
            {
                var dialog = new CustomMessageBox(message, title, isError);
                
                // Set owner to main window if it's open and visible
                var owner = System.Windows.Application.Current.MainWindow;
                if (owner != null && owner.IsVisible)
                {
                    dialog.Owner = owner;
                }
                
                dialog.ShowDialog();
            });
        }
    }
}
