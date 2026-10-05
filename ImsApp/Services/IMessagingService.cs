using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using ImsApp.Model;
using ImsApp.Core.Model;
using ImsApp.Core.Services;
using ImsApp.Core.Sip;
using ImsApp.Core.Sip.Events;
using ImsApp.Core.Utils;

using C = ImsApp.Core.Model.Configuration.ConfFolder;
using E = ImsApp.Core.Model.Configuration.ConfEntry;

namespace ImsApp.Services
{
    /// <summary>
    /// Contact list and SMS. With no XCAP in this build, contacts live in
    /// contacts.json next to the executable.
    /// </summary>
    public interface IMessagingService
    {
        ObservableCollection<Contact> Contacts { get; }

        /// <summary>Get a contact by number, creating it if it does not exist.</summary>
        Contact GetOrAdd(string number, string displayName = null);

        void Remove(Contact contact);
        void Save();

        /// <summary>Send an SMS. Returns whether the stack accepted it.</summary>
        bool SendSms(Contact contact, string text);

        /// <summary>
        /// Local test mode, true while unregistered. Nothing is actually sent; a reply
        /// is simulated locally so the UI flow can be exercised without IMS.
        /// </summary>
        bool IsLocalMode { get; }

        /// <summary>Raised on an incoming message, already on the UI thread.</summary>
        event EventHandler<Contact> MessageReceived;
    }

    public class MessagingService : IMessagingService, IDisposable
    {
        private readonly ISipService _sip;
        private readonly IConfigurationService _config;
        private readonly IUiDispatcher _ui;
        private readonly string _path;

        public ObservableCollection<Contact> Contacts { get; } = new ObservableCollection<Contact>();

        public event EventHandler<Contact> MessageReceived;

        public MessagingService(ISipService sip, IConfigurationService config, IUiDispatcher ui)
        {
            _sip = sip;
            _config = config;
            _ui = ui;

            // Next to the executable, same as profile.xml.
            _path = Path.Combine(AppContext.BaseDirectory, "contacts.json");

            Load();
            _sip.onMessagingEvent += OnMessagingEvent;
        }

        #region Persistence

        private sealed class Dto
        {
            public string DisplayName { get; set; }
            public string Number { get; set; }
            public bool IsFavorite { get; set; }
            public DateTime LastActivity { get; set; }
            public string LastMessage { get; set; }
        }

        private void Load()
        {
            try
            {
                if (!File.Exists(_path)) return;
                var list = JsonSerializer.Deserialize<List<Dto>>(File.ReadAllText(_path));
                if (list == null) return;

                foreach (var d in list)
                {
                    Contacts.Add(new Contact
                    {
                        DisplayName = d.DisplayName,
                        Number = d.Number,
                        IsFavorite = d.IsFavorite,
                        LastActivity = d.LastActivity,
                        LastMessage = d.LastMessage,
                    });
                }
            }
            catch { /* start with an empty list if the file is corrupt */ }
        }

        public void Save()
        {
            try
            {
                var dir = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                var list = Contacts.Select(c => new Dto
                {
                    DisplayName = c.DisplayName,
                    Number = c.Number,
                    IsFavorite = c.IsFavorite,
                    LastActivity = c.LastActivity,
                    LastMessage = c.LastMessage,
                }).ToList();

                File.WriteAllText(_path,
                    JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { /* a failed save must not break the session */ }
        }

        #endregion

        #region Contacts

        public Contact GetOrAdd(string number, string displayName = null)
        {
            if (string.IsNullOrWhiteSpace(number)) return null;

            var key = Normalize(number);
            var existing = Contacts.FirstOrDefault(c => Normalize(c.Number) == key);
            if (existing != null)
            {
                if (!string.IsNullOrWhiteSpace(displayName) && string.IsNullOrWhiteSpace(existing.DisplayName))
                    existing.DisplayName = displayName;
                return existing;
            }

            var contact = new Contact { Number = number.Trim(), DisplayName = displayName };
            Contacts.Add(contact);
            Save();
            return contact;
        }

        public void Remove(Contact contact)
        {
            if (contact == null) return;
            Contacts.Remove(contact);
            Save();
        }

        /// <summary>
        /// Reduce any form of identity to one comparable number string.
        ///
        /// Forms that actually turn up:
        ///   0910000004
        ///   sip:0910000004@ims.mnc005.mcc466.3gppnetwork.org
        ///   "tel:101"&lt;sip:101@ims...&gt;;tag=123
        ///   sip:0910000004;phone-context=ims.mnc005.mcc466.3gppnetwork.org@ims...;user=phone
        ///
        /// The last is a tel URI rendered as SIP, which is what the handset sends.
        /// phone-context is URI syntax, not part of the number: leaving it in splits one
        /// person into two contacts and loses the call session with them.
        /// </summary>
        private static string Normalize(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return string.Empty;
            var t = s.Trim();

            // name-addr form: keep only the URI inside the angle brackets.
            var lt = t.IndexOf('<');
            if (lt >= 0)
            {
                var gt = t.IndexOf('>', lt + 1);
                t = gt > lt ? t.Substring(lt + 1, gt - lt - 1) : t.Substring(lt + 1);
            }

            var phone = UriUtils.GetValidPhoneNumber(t);
            if (!string.IsNullOrEmpty(phone)) return phone.TrimStart('+');

            var at = t.IndexOf('@');
            var user = at > 0 ? t.Substring(0, at) : t;

            // Strip URI parameters before the scheme, so a ':' or '@' inside a
            // parameter value (phone-context holds a domain) cannot confuse it.
            var semi = user.IndexOf(';');
            if (semi >= 0) user = user.Substring(0, semi);

            var colon = user.LastIndexOf(':');   // sip: / sips: / tel:
            if (colon >= 0) user = user.Substring(colon + 1);

            return user.TrimStart('+');
        }

        #endregion

        #region Send / receive

        /// <summary>Falls back to local test mode while unregistered.</summary>
        public bool IsLocalMode => !_sip.IsRegistered;

        public bool SendSms(Contact contact, string text)
        {
            if (contact == null || string.IsNullOrEmpty(text)) return false;

            if (IsLocalMode)
            {
                SimulateEcho(contact, text);
                return true;
            }

            var smsc = _config.Get(C.RCS, E.SMSC, Configuration.DEFAULT_RCS_SMSC);
            var toUri = UriUtils.GetValidSipUri(contact.Number);

            MyMessagingSession session = null;
            try
            {
                session = new MyMessagingSession(_sip.SipStack, toUri);
                // Wrapped as RP-DATA per 3GPP TS 24.341 and handed to the SMSC.
                return session.SendBinaryMessage(text, smsc);
            }
            catch
            {
                return false;
            }
            finally
            {
                try { session?.Dispose(); } catch { }
            }
        }

        /// <summary>
        /// Local test mode: produce a reply after a short delay, so the receive path
        /// (including the auto-opening conversation window) can be exercised too.
        /// </summary>
        private void SimulateEcho(Contact contact, string text)
        {
            System.Threading.Tasks.Task.Delay(600).ContinueWith(_ =>
            {
                _ui.Invoke(() =>
                {
                    var reply = $"[本機回覆] {text}";
                    contact.Messages.Add(new Message
                    {
                        Direction = MessageDirection.Incoming,
                        Text = reply,
                        State = MessageState.Received,
                    });
                    contact.LastActivity = DateTime.Now;
                    contact.LastMessage = reply;
                    contact.Unread++;
                    Save();

                    MessageReceived?.Invoke(this, contact);
                });
            });
        }

        private void OnMessagingEvent(object sender, MessagingEventArgs e)
        {
            if (e.Type != MessagingEventTypes.INCOMING) return;

            var from = e.GetExtra(MessagingEventArgs.EXTRA_REMOTE_PARTY) as string;
            var text = DecodePayload(e.Payload);
            if (string.IsNullOrEmpty(from)) return;

            _ui.Invoke(() =>
            {
                var contact = GetOrAdd(from);
                if (contact == null) return;

                contact.Messages.Add(new Message
                {
                    Direction = MessageDirection.Incoming,
                    Text = text,
                    State = MessageState.Received,
                });

                contact.LastActivity = DateTime.Now;
                contact.LastMessage = text;
                contact.Unread++;
                Save();

                MessageReceived?.Invoke(this, contact);
            });
        }

        private static string DecodePayload(byte[] payload)
        {
            if (payload == null || payload.Length == 0) return string.Empty;
            try { return Encoding.UTF8.GetString(payload).TrimEnd('\0'); }
            catch { return string.Empty; }
        }

        #endregion

        public void Dispose()
        {
            _sip.onMessagingEvent -= OnMessagingEvent;
            Save();
        }
    }
}
