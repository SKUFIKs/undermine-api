namespace UnderMineApi.Services;

public sealed class ApplicationOperationException : Exception
{
    public int StatusCode { get; }
    public string ErrorCode { get; }

    public ApplicationOperationException(int statusCode, string errorCode, string message)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
    }
}
