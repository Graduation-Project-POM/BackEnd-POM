namespace MIO.Core.Settings
{
    public class AppException : Exception
    {
        public int StatusCode { get; }
        public string ErrorCode { get; }

        /// <summary>For 429 answers: seconds until a new attempt makes sense (Retry-After header).</summary>
        public int? RetryAfterSeconds { get; init; }

        public AppException(string message, int statusCode)
            : this("ERROR", message, statusCode) { }

        public AppException(string errorCode, string message, int statusCode)
            : base(message)
        {
            ErrorCode = errorCode;
            StatusCode = statusCode;
        }
    }
}
