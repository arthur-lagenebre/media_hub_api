namespace MediaHub.Http;

/// <summary>Un refus destiné au client : le code HTTP et un message en français, rendu en {"error": "…"}.</summary>
public class HttpError(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}
