using System;

namespace Curitor.Core.Abstractions
{
    /// <summary>
    /// A request to change simulation state. Intents carry intent data only: no sender, no authority.
    /// Flow: Intent -> Validate -> Apply.
    /// </summary>
    public interface IIntent
    {
    }

    /// <summary>
    /// Transport wrapper around an intent. The pipeline stamps <see cref="Sender"/> from the transport,
    /// never from the intent payload.
    /// </summary>
    public readonly struct IntentEnvelope
    {
        public IIntent Intent { get; }

        /// <summary>Set by the pipeline from the transport; <see cref="SenderId.None"/> until stamped.</summary>
        public SenderId Sender { get; }

        /// <summary>Per-sender sequence number for ordering and duplicate detection.</summary>
        public uint Sequence { get; }

        /// <summary>Simulation tick the sender targeted; used by the authority to order and validate.</summary>
        public long TargetTick { get; }

        public IntentEnvelope(IIntent intent, uint sequence, long targetTick)
            : this(intent, SenderId.None, sequence, targetTick)
        {
        }

        private IntentEnvelope(IIntent intent, SenderId sender, uint sequence, long targetTick)
        {
            Intent = intent ?? throw new ArgumentNullException(nameof(intent));
            Sender = sender;
            Sequence = sequence;
            TargetTick = targetTick;
        }

        public bool IsStamped => !Sender.IsNone;

        /// <summary>Returns a copy stamped with the transport-derived sender. Restamping is refused.</summary>
        public IntentEnvelope WithSender(SenderId sender)
        {
            if (sender.IsNone) throw new ArgumentException("Sender must not be None.", nameof(sender));
            if (IsStamped) throw new InvalidOperationException("Envelope is already stamped by the pipeline.");
            return new IntentEnvelope(Intent, sender, Sequence, TargetTick);
        }
    }
}
