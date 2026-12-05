namespace Bellhop.Redis.Reset;

/// <summary>Where the store stands with the server on its current connection.</summary>
internal enum RedisStoreState
{
    /// <summary>The store has not checked the server on this connection yet, or the check did not pass: no call goes through until one does.</summary>
    Connecting = 0,

    /// <summary>The store checked the server on this connection, and calls go through.</summary>
    Ready = 1,

    /// <summary>Ready, while the store repairs what it found after a reset of the server; a lost connection still makes it Connecting.</summary>
    Reconciling = 2,
}
