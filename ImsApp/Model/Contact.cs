using System;
using System.Collections.ObjectModel;
using Prism.Mvvm;

namespace ImsApp.Model
{
    /// <summary>Someone we talk to, identified by number or SIP URI.</summary>
    public class Contact : BindableBase
    {
        private string _displayName;
        /// <summary>Display name. Left empty, the UI falls back to the number.</summary>
        public string DisplayName
        {
            get => _displayName;
            set
            {
                if (!SetProperty(ref _displayName, value)) return;
                RaisePropertyChanged(nameof(Caption));
                RaisePropertyChanged(nameof(SubCaption));
            }
        }

        private string _number;
        /// <summary>Number or SIP URI as entered, e.g. 100 or sip:100@ims...</summary>
        public string Number
        {
            get => _number;
            set
            {
                if (!SetProperty(ref _number, value)) return;
                RaisePropertyChanged(nameof(Caption));
                RaisePropertyChanged(nameof(SubCaption));
            }
        }

        private bool _isFavorite;
        /// <summary>Pinned to the favourites section.</summary>
        public bool IsFavorite
        {
            get => _isFavorite;
            set => SetProperty(ref _isFavorite, value);
        }

        private DateTime _lastActivity;
        public DateTime LastActivity
        {
            get => _lastActivity;
            set { if (SetProperty(ref _lastActivity, value)) RaisePropertyChanged(nameof(LastActivityText)); }
        }

        private string _lastMessage;
        /// <summary>Summary of the last message, shown in the history list.</summary>
        public string LastMessage
        {
            get => _lastMessage;
            set => SetProperty(ref _lastMessage, value);
        }

        private int _unread;
        public int Unread
        {
            get => _unread;
            set { if (SetProperty(ref _unread, value)) RaisePropertyChanged(nameof(HasUnread)); }
        }

        public bool HasUnread => Unread > 0;

        /// <summary>Primary text shown in the list.</summary>
        public string Caption => string.IsNullOrWhiteSpace(DisplayName) ? Number : DisplayName;

        /// <summary>
        /// Secondary text beside the primary. Empty when no display name is set, since
        /// Caption is then the number itself and it would appear twice.
        /// </summary>
        public string SubCaption => string.IsNullOrWhiteSpace(DisplayName) ? string.Empty : Number;

        public string LastActivityText
        {
            get
            {
                if (LastActivity == default) return string.Empty;
                var span = DateTime.Now - LastActivity;
                if (span.TotalMinutes < 1) return "剛剛";
                if (span.TotalHours < 1) return $"{(int)span.TotalMinutes} 分鐘前";
                if (LastActivity.Date == DateTime.Today) return LastActivity.ToString("HH:mm");
                if (span.TotalDays < 7) return LastActivity.ToString("ddd HH:mm");
                return LastActivity.ToString("yyyy/MM/dd");
            }
        }

        /// <summary>Messages for this contact. In memory only, not persisted.</summary>
        public ObservableCollection<Message> Messages { get; } = new ObservableCollection<Message>();
    }

    public enum MessageDirection { Incoming, Outgoing }

    public enum MessageState { Sending, Sent, Delivered, Failed, Received }

    /// <summary>
    /// Kind of entry in a conversation. Call records and messages share one timeline
    /// but are drawn differently: messages as left/right bubbles, calls as a centred
    /// single line.
    /// </summary>
    public enum MessageKind { Text, Call }

    public class Message : BindableBase
    {
        public MessageDirection Direction { get; set; }
        public MessageKind Kind { get; set; } = MessageKind.Text;
        public string Text { get; set; }
        public DateTime Timestamp { get; set; } = DateTime.Now;

        public bool IsCall => Kind == MessageKind.Call;

        private MessageState _state;
        public MessageState State
        {
            get => _state;
            set { if (SetProperty(ref _state, value)) RaisePropertyChanged(nameof(StateText)); }
        }

        public bool IsOutgoing => Direction == MessageDirection.Outgoing;
        public string TimeText => Timestamp.ToString("HH:mm");

        public string StateText => Kind == MessageKind.Call
            ? string.Empty          // a call record has no delivery state
            : State switch
            {
                MessageState.Sending => "傳送中…",
                MessageState.Sent => "已送出",
                MessageState.Delivered => "已送達",
                MessageState.Failed => "傳送失敗",
                _ => string.Empty,
            };
    }
}
