using System;

namespace Synode.Inventor.AddIn.SynodeApi
{
    /// <summary>Expected error with a user-facing message (settings, network, upload...).</summary>
    public class SynodeException : Exception
    {
        public SynodeException(string message) : base(message)
        {
        }
    }

    /// <summary>The user is not (or no longer) logged in to Synode: logging in again may fix it.</summary>
    public sealed class AuthException : SynodeException
    {
        public AuthException(string message) : base(message)
        {
        }
    }

    /// <summary>Failed plugin API request. <see cref="Status"/> is 0 when the server could not be reached.</summary>
    public sealed class SynodeHttpException : Exception
    {
        public SynodeHttpException(int status, string code, string description, bool retryable) : base(description)
        {
            Status = status;
            Code = code;
            Retryable = retryable;
        }

        public int Status { get; }
        public string Code { get; }
        public bool Retryable { get; }
        public string Description => Message;
    }
}
