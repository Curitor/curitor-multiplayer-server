using System;

namespace Curitor.Core.Abstractions
{
    /// <summary>A failure with a stable machine-readable code and a human-readable message.</summary>
    public readonly struct Error : IEquatable<Error>
    {
        public string Code { get; }
        public string Message { get; }

        public Error(string code, string message)
        {
            if (string.IsNullOrEmpty(code)) throw new ArgumentException("Error code must not be empty.", nameof(code));
            Code = code;
            Message = message ?? string.Empty;
        }

        public bool Equals(Error other) => Code == other.Code && Message == other.Message;
        public override bool Equals(object obj) => obj is Error other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Code, Message);
        public override string ToString() => Code + ": " + Message;
    }

    /// <summary>Outcome of an operation without a value.</summary>
    public readonly struct Result
    {
        private readonly Error _error;

        public bool IsSuccess { get; }
        public bool IsFailure => !IsSuccess;

        public Error Error => IsSuccess
            ? throw new InvalidOperationException("A successful Result has no error.")
            : _error;

        private Result(bool isSuccess, Error error)
        {
            IsSuccess = isSuccess;
            _error = error;
        }

        public static Result Success() => new Result(true, default);
        public static Result Failure(Error error) => new Result(false, error);
        public static Result Failure(string code, string message) => new Result(false, new Error(code, message));
    }

    /// <summary>Outcome of an operation with a value.</summary>
    public readonly struct Result<T>
    {
        private readonly T _value;
        private readonly Error _error;

        public bool IsSuccess { get; }
        public bool IsFailure => !IsSuccess;

        public T Value => IsSuccess
            ? _value
            : throw new InvalidOperationException("A failed Result has no value: " + _error);

        public Error Error => IsSuccess
            ? throw new InvalidOperationException("A successful Result has no error.")
            : _error;

        private Result(bool isSuccess, T value, Error error)
        {
            IsSuccess = isSuccess;
            _value = value;
            _error = error;
        }

        public static Result<T> Success(T value) => new Result<T>(true, value, default);
        public static Result<T> Failure(Error error) => new Result<T>(false, default, error);
        public static Result<T> Failure(string code, string message) => new Result<T>(false, default, new Error(code, message));
    }
}
