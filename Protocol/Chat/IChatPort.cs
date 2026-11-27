using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Curitor.Core.Abstractions;

namespace Curitor.Chat
{
    /// <summary>
    /// Port of the lobby chat. Adapters: <see cref="LocalChat"/> (offline, in memory), later an HTTP/JSON client with long-poll against the chat service,
    /// or a buyer's own backend. All adapters pass <c>ChatPortContract</c>, follow the same rules and answer with the stable codes of <see cref="ChatErrors"/>.
    /// The sender is stated by the transport (the caller of the port), never by the message body.
    /// </summary>
    [ExtensionPoint("0.1")]
    public interface IChatPort
    {
        /// <summary>Posts free text or a quick message. Success carries the stored message (with its room id and tick).</summary>
        Task<Result<ChatMessage>> SendAsync(ChatSendRequest request, CancellationToken cancellationToken = default);

        /// <summary>
        /// Polls: messages of the room with an id greater than <paramref name="afterId"/> (0 = from the oldest kept), oldest first, at most
        /// <paramref name="limit"/>. Only members may read. Messages that left the ring buffer are gone; the result then starts at the oldest kept one.
        /// </summary>
        Task<Result<IReadOnlyList<ChatMessage>>> ReceiveAsync(ChatRoomId room, ChatSender member, long afterId, int limit, CancellationToken cancellationToken = default);

        /// <summary>Reports a message still in the buffer. Accepted means handed to the report sink; the module takes no action.</summary>
        Task<Result> ReportAsync(ChatRoomId room, ChatSender reporter, long messageId, string reason, CancellationToken cancellationToken = default);
    }
}
