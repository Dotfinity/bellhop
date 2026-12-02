namespace Bellhop.Storage;

/// <summary>
/// The store reached its server and refuses to work on it, as the server cannot hold the store's data safely, such as a
/// Redis server without scripting. Not an outage: a starting node fails its start instead of trying again.
/// </summary>
internal sealed class StoreServerRefusedException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
    public StoreServerRefusedException()
    {
    }

    /// <summary>Creates the exception with a message, which names the server setting to change.</summary>
    /// <param name="message">The message; never a connection string or a secret.</param>
    public StoreServerRefusedException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and the exception that caused it.</summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The cause.</param>
    public StoreServerRefusedException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}
