using System.Collections.Specialized;
using System.Windows;
using ImsApp.Model;
using ImsApp.ViewModels;

namespace ImsApp.Views
{
    public partial class ConversationWindow : Window
    {
        private readonly ConversationViewModel _vm;
        private readonly INotifyCollectionChanged _messages;

        public ConversationWindow(ConversationViewModel vm)
        {
            InitializeComponent();
            _vm = vm;
            DataContext = vm;

            // Scroll to the bottom when a new message arrives.
            _messages = vm.Contact.Messages;
            _messages.CollectionChanged += OnMessagesChanged;

            Activated += (s, e) => vm.MarkRead();
            Loaded += (s, e) => ScrollToEnd();

            Closed += (s, e) =>
            {
                _messages.CollectionChanged -= OnMessagesChanged;
                vm.Dispose();
            };
        }

        public Contact Contact => _vm?.Contact;

        private void OnMessagesChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.Action == NotifyCollectionChangedAction.Add) ScrollToEnd();
        }

        /// <summary>
        /// Enter sends, Shift+Enter inserts a newline.
        ///
        /// PreviewKeyDown rather than a KeyBinding: TextBox implements AcceptsReturn in a
        /// class-level KeyDown handler, and InputBindings order against it unreliably,
        /// which shows up as "sometimes sends, sometimes newlines".
        /// </summary>
        private void Draft_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            // While the IME is composing, Enter accepts a candidate rather than sending.
            // WPF reports e.Key as ImeProcessed then, with the real key in
            // ImeProcessedKey. Without this, picking a Chinese candidate sends a partial
            // message.
            if (e.Key == System.Windows.Input.Key.ImeProcessed) return;

            if (e.Key != System.Windows.Input.Key.Enter) return;

            // Shift+Enter: leave TextBox's own newline behaviour alone.
            if ((System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Shift) != 0) return;

            e.Handled = true;

            // Prism's DelegateCommand exposes a parameterless overload;
            // ICommand.Execute(object) is an explicit implementation and is not callable
            // through the DelegateCommand type.
            var cmd = _vm?.SendCommand;
            if (cmd != null && cmd.CanExecute()) cmd.Execute();
        }

        private void ScrollToEnd()
        {
            // Scrolling before layout completes does nothing, so queue it at a lower priority.
            Dispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.ContextIdle,
                new System.Action(() => MessageScroll?.ScrollToEnd()));
        }
    }
}
