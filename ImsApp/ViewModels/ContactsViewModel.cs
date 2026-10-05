using System;
using System.ComponentModel;
using System.Linq;
using System.Windows.Data;
using ImsApp.Model;
using ImsApp.Services;
using Prism.Commands;
using Prism.Mvvm;
using Prism.Navigation;

namespace ImsApp.ViewModels
{
    /// <summary>
    /// Contacts page: pinned favourites on top, history below sorted by last activity.
    /// Selecting an entry opens that contact's own conversation window.
    /// </summary>
    public class ContactsViewModel : BindableBase, IDestructible
    {
        private readonly IMessagingService _messaging;
        private readonly ICallService _calls;
        private readonly IConversationLauncher _launcher;

        public ContactsViewModel(IMessagingService messaging, ICallService calls, IConversationLauncher launcher)
        {
            _messaging = messaging;
            _calls = calls;
            _launcher = launcher;

            // One source, two views: pinned, and the rest by time.
            Favorites = new ListCollectionView(_messaging.Contacts)
            {
                Filter = o => o is Contact c && c.IsFavorite,
            };
            Favorites.SortDescriptions.Add(new SortDescription(nameof(Contact.Caption), ListSortDirection.Ascending));

            Recent = new ListCollectionView(_messaging.Contacts)
            {
                Filter = o => o is Contact c && !c.IsFavorite,
            };
            Recent.SortDescriptions.Add(new SortDescription(nameof(Contact.LastActivity), ListSortDirection.Descending));

            OpenCommand = new DelegateCommand<Contact>(Open);
            ToggleFavoriteCommand = new DelegateCommand<Contact>(ToggleFavorite);
            RemoveCommand = new DelegateCommand<Contact>(Remove);
            AddCommand = new DelegateCommand(Add, () => !string.IsNullOrWhiteSpace(NewNumber))
                .ObservesProperty(() => NewNumber);

            _messaging.MessageReceived += OnMessageReceived;
            _calls.IncomingCall += OnIncomingCall;
        }

        public ListCollectionView Favorites { get; }
        public ListCollectionView Recent { get; }

        private string _newNumber = string.Empty;
        /// <summary>Number entry for adding a contact or starting a conversation directly.</summary>
        public string NewNumber
        {
            get => _newNumber;
            set => SetProperty(ref _newNumber, value);
        }

        public DelegateCommand<Contact> OpenCommand { get; }
        public DelegateCommand<Contact> ToggleFavoriteCommand { get; }
        public DelegateCommand<Contact> RemoveCommand { get; }
        public DelegateCommand AddCommand { get; }

        private void Open(Contact contact)
        {
            if (contact == null) return;
            _launcher.Open(contact);
        }

        private void Add()
        {
            var number = NewNumber?.Trim();
            if (string.IsNullOrWhiteSpace(number)) return;

            var contact = _messaging.GetOrAdd(number);
            NewNumber = string.Empty;
            Refresh();

            if (contact != null) _launcher.Open(contact);
        }

        private void ToggleFavorite(Contact contact)
        {
            if (contact == null) return;
            contact.IsFavorite = !contact.IsFavorite;
            _messaging.Save();
            Refresh();
        }

        private void Remove(Contact contact)
        {
            if (contact == null) return;
            _messaging.Remove(contact);
            Refresh();
        }

        private void OnMessageReceived(object sender, Contact contact)
        {
            // Open and raise the window on an incoming message, without taking focus.
            _launcher.Open(contact, activate: false);
            Refresh();
        }

        private void OnIncomingCall(object sender, Contact contact)
        {
            // Same for an incoming call; the call bar shows answer and reject.
            _launcher.Open(contact, activate: false);
            Refresh();
        }

        /// <summary>The filters and sort keys depend on contact state, so refresh explicitly.</summary>
        private void Refresh()
        {
            Favorites.Refresh();
            Recent.Refresh();
        }

        public void Destroy()
        {
            _messaging.MessageReceived -= OnMessageReceived;
            _calls.IncomingCall -= OnIncomingCall;
        }
    }
}
