using System;
using Curitor.Core.Abstractions;

namespace Curitor.Chat
{
    /// <summary>Stable failure codes of <see cref="IChatPort"/>. Messages carry the fix hint. Servers and other adapters use the same codes.</summary>
    public static class ChatErrors
    {
        public const string Rate = "chat.rate";
        public const string Filtered = "chat.filtered";
        public const string TooLong = "chat.too_long";
        public const string NotMember = "chat.not_member";
        public const string Disabled = "chat.disabled";
        public const string Duplicate = "chat.duplicate";
        public const string Empty = "chat.empty";
        public const string InvalidRequest = "chat.invalid";
        public const string UnknownQuickMessage = "chat.quick.unknown";
        public const string UnknownMessage = "chat.message.unknown";
    }

    /// <summary>Chat room identity. In multiplayer a room is a lobby, so this is the lobby session id. Non-empty, at most <see cref="MaxLength"/> characters.</summary>
    public readonly struct ChatRoomId : IEquatable<ChatRoomId>
    {
        public const int MaxLength = 64;

        private readonly string _value;

        public string Value => _value ?? string.Empty;
        public bool IsEmpty => string.IsNullOrEmpty(_value);

        public ChatRoomId(string value)
        {
            if (!IsValid(value)) throw new ArgumentException("Invalid chat room id '" + value + "'. Use 1 to " + MaxLength + " characters without whitespace.", nameof(value));
            _value = value;
        }

        public static bool IsValid(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > MaxLength) return false;
            for (int i = 0; i < value.Length; i++) if (char.IsWhiteSpace(value[i])) return false;
            return true;
        }

        public bool Equals(ChatRoomId other) => string.Equals(Value, other.Value, StringComparison.Ordinal);
        public override bool Equals(object obj) => obj is ChatRoomId other && Equals(other);
        public override int GetHashCode() => Value.GetHashCode();
        public override string ToString() => Value;
        public static bool operator ==(ChatRoomId a, ChatRoomId b) => a.Equals(b);
        public static bool operator !=(ChatRoomId a, ChatRoomId b) => !a.Equals(b);
    }

    /// <summary>
    /// Who writes. <see cref="Id"/> is assigned by the transport (the lobby seat), never taken from the message body.
    /// <see cref="DisplayName"/> is cosmetic.
    /// </summary>
    public readonly struct ChatSender : IEquatable<ChatSender>
    {
        public const int MaxIdLength = 64;
        public const int MaxNameLength = 32;

        public string Id { get; }
        public string DisplayName { get; }

        public bool IsValid => !string.IsNullOrEmpty(Id) && Id.Length <= MaxIdLength && (DisplayName == null || DisplayName.Length <= MaxNameLength);

        public ChatSender(string id, string displayName = "")
        {
            Id = id;
            DisplayName = displayName ?? string.Empty;
        }

        public bool Equals(ChatSender other) => Id == other.Id && DisplayName == other.DisplayName;
        public override bool Equals(object obj) => obj is ChatSender other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Id, DisplayName);
        public override string ToString() => DisplayName + "(" + Id + ")";
        public static bool operator ==(ChatSender a, ChatSender b) => a.Equals(b);
        public static bool operator !=(ChatSender a, ChatSender b) => !a.Equals(b);
    }

    /// <summary>What a sender asks to post: free text or a quick message (not both).</summary>
    public readonly struct ChatSendRequest
    {
        public ChatRoomId Room { get; }
        public ChatSender Sender { get; }

        /// <summary>Caller-chosen id making a retry harmless: the same (sender, id) pair is posted once. Empty: no duplicate protection.</summary>
        public string ClientMessageId { get; }

        /// <summary>Free text. Null or empty when <see cref="QuickId"/> is used.</summary>
        public string Text { get; }

        /// <summary>Quick message by StableId. Empty for free text.</summary>
        public StableId QuickId { get; }

        public ChatSendRequest(ChatRoomId room, ChatSender sender, string clientMessageId, string text, StableId quickId = default)
        {
            Room = room;
            Sender = sender;
            ClientMessageId = clientMessageId ?? string.Empty;
            Text = text;
            QuickId = quickId;
        }

        public static ChatSendRequest Free(ChatRoomId room, ChatSender sender, string text, string clientMessageId = "") =>
            new ChatSendRequest(room, sender, clientMessageId, text);

        public static ChatSendRequest Quick(ChatRoomId room, ChatSender sender, StableId quickId, string clientMessageId = "") =>
            new ChatSendRequest(room, sender, clientMessageId, null, quickId);
    }

    /// <summary>A posted message. <see cref="Id"/> grows by one per room, so polling with "after" never misses or repeats.</summary>
    public readonly struct ChatMessage : IEquatable<ChatMessage>
    {
        public long Id { get; }
        public ChatRoomId Room { get; }
        public ChatSender Sender { get; }
        public string ClientMessageId { get; }

        /// <summary>Text shown. For a quick message the default text of the set; clients may localize through <see cref="QuickId"/>.</summary>
        public string Text { get; }

        public StableId QuickId { get; }
        public bool IsQuick => !QuickId.IsEmpty;

        /// <summary>Clock tick at which the room accepted the message.</summary>
        public long Tick { get; }

        public ChatMessage(long id, ChatRoomId room, ChatSender sender, string clientMessageId, string text, StableId quickId, long tick)
        {
            Id = id;
            Room = room;
            Sender = sender;
            ClientMessageId = clientMessageId ?? string.Empty;
            Text = text ?? string.Empty;
            QuickId = quickId;
            Tick = tick;
        }

        public bool Equals(ChatMessage other) =>
            Id == other.Id && Room == other.Room && Sender == other.Sender && ClientMessageId == other.ClientMessageId
            && Text == other.Text && QuickId == other.QuickId && Tick == other.Tick;
        public override bool Equals(object obj) => obj is ChatMessage other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Id, Room, Sender, Text, Tick);
    }

    /// <summary>A member's report of a message. Goes to an <see cref="IReportSink"/>; the module never acts on it.</summary>
    public readonly struct ChatReport
    {
        public const int MaxReasonLength = 200;

        public ChatRoomId Room { get; }
        public ChatSender Reporter { get; }
        public ChatMessage Message { get; }
        public string Reason { get; }

        public ChatReport(ChatRoomId room, ChatSender reporter, ChatMessage message, string reason)
        {
            Room = room;
            Reporter = reporter;
            Message = message;
            Reason = reason ?? string.Empty;
        }
    }
}
