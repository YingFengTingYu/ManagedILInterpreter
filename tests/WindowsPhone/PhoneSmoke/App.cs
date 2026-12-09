using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Navigation;
using Microsoft.Phone.Controls;

namespace Wp7Smoke
{
    public sealed class App : Application
    {
        private readonly PhoneApplicationFrame frame = new PhoneApplicationFrame();

        public App()
        {
            frame.Navigated += FirstNavigation;
            frame.NavigationFailed += NavigationFailed;
        }

        private void FirstNavigation(object sender, NavigationEventArgs args)
        {
            frame.Navigated -= FirstNavigation;
            RootVisual = frame;
        }

        private void NavigationFailed(object sender, NavigationFailedEventArgs args)
        {
            args.Handled = true;
            RootVisual = new TextBlock { Text = "NAVIGATION FAILED: " + args.Exception.Message, TextWrapping = TextWrapping.Wrap };
        }
    }

    public sealed class MainPage : PhoneApplicationPage
    {
        public MainPage()
        {
            var output = new TextBlock {
                Margin = new Thickness(24),
                FontSize = 28,
                TextWrapping = TextWrapping.Wrap
            };
            Content = output;
            Loaded += delegate { Run(output); };
        }

        private static void Run(TextBlock output)
        {
            try
            {
                var uri = new Uri("/Wp7Smoke;component/guest.bin", UriKind.Relative);
                var resource = Application.GetResourceStream(uri);
                if (resource == null) throw new InvalidOperationException("Embedded guest image missing.");
                byte[] image;
                using (var stream = resource.Stream)
                using (var copy = new MemoryStream())
                {
                    var buffer = new byte[4096];
                    int count;
                    while ((count = stream.Read(buffer, 0, buffer.Length)) != 0)
                    {
                        if (copy.Length + count > 65536) throw new InvalidOperationException("Unexpected probe size.");
                        copy.Write(buffer, 0, count);
                    }
                    image = copy.ToArray();
                }
                output.Text = "WP7 READER PROBE PASSED\n" + Wp7CecilProbe.Reader.Inspect(image) +
                    "\nByte views and frame timer checks passed.\nGuest IL not executed.";
            }
            catch (Exception e)
            {
                output.Text = "WP7 READER PROBE FAILED\n" + e.GetType().FullName + "\n" + e.Message;
            }
        }
    }
}
