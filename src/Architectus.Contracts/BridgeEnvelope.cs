using System;

namespace Architectus.Contracts
{
    public sealed class BridgeError
    {
        public BridgeError(string code, string message, string? details = null)
        {
            if (string.IsNullOrWhiteSpace(code))
            {
                throw new ArgumentException("Error code cannot be null or whitespace.", nameof(code));
            }

            if (string.IsNullOrWhiteSpace(message))
            {
                throw new ArgumentException("Error message cannot be null or whitespace.", nameof(message));
            }

            Code = code;
            Message = message;
            Details = details;
        }

        public string Code { get; }

        public string Message { get; }

        public string? Details { get; }
    }

    public sealed class BridgeRequest
    {
        public BridgeRequest(string requestId, string operation, string? payloadJson = null)
        {
            if (string.IsNullOrWhiteSpace(requestId))
            {
                throw new ArgumentException("Request identifier cannot be null or whitespace.", nameof(requestId));
            }

            if (string.IsNullOrWhiteSpace(operation))
            {
                throw new ArgumentException("Operation name cannot be null or whitespace.", nameof(operation));
            }

            RequestId = requestId;
            Operation = operation;
            PayloadJson = payloadJson;
        }

        public string RequestId { get; }

        public string Operation { get; }

        public string? PayloadJson { get; }
    }

    public sealed class BridgeResponse
    {
        private BridgeResponse(string requestId, bool isSuccess, string? payloadJson, BridgeError? error)
        {
            if (string.IsNullOrWhiteSpace(requestId))
            {
                throw new ArgumentException("Request identifier cannot be null or whitespace.", nameof(requestId));
            }

            RequestId = requestId;
            IsSuccess = isSuccess;
            PayloadJson = payloadJson;
            Error = error;
        }

        public string RequestId { get; }

        public bool IsSuccess { get; }

        public string? PayloadJson { get; }

        public BridgeError? Error { get; }

        public static BridgeResponse Success(string requestId, string? payloadJson = null)
        {
            return new BridgeResponse(requestId, true, payloadJson, null);
        }

        public static BridgeResponse Failure(string requestId, BridgeError error)
        {
            if (error == null)
            {
                throw new ArgumentNullException(nameof(error));
            }

            return new BridgeResponse(requestId, false, null, error);
        }
    }
}
