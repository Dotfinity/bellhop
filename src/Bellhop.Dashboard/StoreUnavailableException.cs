namespace Bellhop.Dashboard;

/// <summary>The dashboard could not read what a request needs from the store; the request is answered 503.</summary>
internal sealed class StoreUnavailableException(string message, Exception? innerException) : Exception(message, innerException);
