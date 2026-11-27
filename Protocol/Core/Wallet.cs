using System;
using System.Threading;
using System.Threading.Tasks;

namespace Curitor.Core.Abstractions
{
    /// <summary>Stable failure codes of <see cref="IWalletPort"/>. Messages carry the fix hint.</summary>
    public static class WalletErrors
    {
        public const string InvalidAmount = "wallet.amount.invalid";
        public const string InvalidCurrency = "wallet.currency.invalid";
        public const string Cancelled = "wallet.cancelled";
        public const string InvalidTransactionId = "wallet.transaction.invalid";
        public const string Insufficient = "wallet.insufficient";
        public const string Overflow = "wallet.overflow";
        public const string TransactionConflict = "wallet.transaction.conflict";
        public const string StorageFailed = "wallet.storage";
    }

    /// <summary>Outcome of a wallet transaction. A replayed transaction returns the original receipt with <see cref="Replayed"/> set.</summary>
    public readonly struct WalletReceipt : IEquatable<WalletReceipt>
    {
        public string TransactionId { get; }
        public StableId Currency { get; }

        /// <summary>Signed change: positive for earn, negative for spend.</summary>
        public long Delta { get; }

        /// <summary>Balance right after the transaction was applied.</summary>
        public long BalanceAfter { get; }

        /// <summary>True when this call only repeated an already applied transaction and changed nothing.</summary>
        public bool Replayed { get; }

        public WalletReceipt(string transactionId, StableId currency, long delta, long balanceAfter, bool replayed)
        {
            TransactionId = transactionId;
            Currency = currency;
            Delta = delta;
            BalanceAfter = balanceAfter;
            Replayed = replayed;
        }

        public WalletReceipt AsReplay() => new WalletReceipt(TransactionId, Currency, Delta, BalanceAfter, true);

        public bool Equals(WalletReceipt other) =>
            TransactionId == other.TransactionId && Currency == other.Currency && Delta == other.Delta
            && BalanceAfter == other.BalanceAfter && Replayed == other.Replayed;
        public override bool Equals(object obj) => obj is WalletReceipt other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(TransactionId, Currency, Delta, BalanceAfter, Replayed);
    }

    /// <summary>
    /// Offline-profile wallet for meta currencies (stars, permanent-upgrade currency). Balances never go negative.
    /// Every write carries a caller-chosen transaction id; repeating an id with the same parameters is a no-op that returns
    /// the original receipt, repeating it with different parameters fails. Online-account currencies are a different scope
    /// and are not written through this port by listen-server code (architecture 5.7).
    /// </summary>
    [ExtensionPoint("0.1")]
    public interface IWalletPort
    {
        /// <summary>Current balance; zero for a currency that was never used.</summary>
        ValueTask<Result<long>> GetBalanceAsync(StableId currency, CancellationToken cancellationToken = default);

        /// <summary>Adds a positive amount.</summary>
        ValueTask<Result<WalletReceipt>> EarnAsync(StableId currency, long amount, string transactionId, CancellationToken cancellationToken = default);

        /// <summary>Removes a positive amount. Fails with <see cref="WalletErrors.Insufficient"/> and changes nothing when the balance is too low.</summary>
        ValueTask<Result<WalletReceipt>> SpendAsync(StableId currency, long amount, string transactionId, CancellationToken cancellationToken = default);
    }
}
