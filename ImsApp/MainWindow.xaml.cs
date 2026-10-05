using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;

namespace ImsApp
{
    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// </summary>
    public partial class MainWindow : Window
    {
        // Constructor injection rather than ViewModelLocator: Prism's convention swaps
        // ".Views." for ".ViewModels." in the namespace, and MainWindow sits in the root
        // namespace with no ".Views." to swap, so the convention looks for
        // ImsApp.MainWindowViewModel and silently binds nothing.
        public MainWindow(ViewModels.MainWindowViewModel vm)
        {
            InitializeComponent();
            DataContext = vm;

            // The tab view models are created by ViewModelLocator, not the container, so
            // walk the visual tree on close to give IDestructible ones a chance to
            // unsubscribe.
            this.Closing += (s, e) =>
            {
                foreach (var d in FindDestructibles(this))
                {
                    try { d.Destroy(); } catch { /* 收尾失敗不阻擋關閉 */ }
                }
            };
        }

        private static IEnumerable<IDestructible> FindDestructibles(DependencyObject root)
        {
            if (root is FrameworkElement fe && fe.DataContext is IDestructible d)
                yield return d;

            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                foreach (var child in FindDestructibles(VisualTreeHelper.GetChild(root, i)))
                    yield return child;
            }
        }
    }
}
