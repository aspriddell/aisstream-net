// AISStream.NET - a high-performance aisstream.io client library for .NET
// Licensed under Apache-2.0 - see the license file for more information

namespace AISStream;

/// <summary>
/// Represents the connection state of an <see cref="AISEventReceiver"/>.
/// </summary>
public enum AISConnectionState
{
    /// <summary>
    /// Not connected to the AIS streaming service.
    /// </summary>
    Disconnected,

    /// <summary>
    /// Establishing an initial connection and sending the subscription request.
    /// </summary>
    Connecting,

    /// <summary>
    /// Connected and receiving events.
    /// </summary>
    Connected,

    /// <summary>
    /// Connection was lost and automatic reconnection is in progress.
    /// </summary>
    Reconnecting,

    /// <summary>
    /// Automatic reconnection exhausted all attempts. The event stream stays open but receives nothing
    /// until <see cref="AISEventReceiver.ConnectAsync"/> is called again.
    /// </summary>
    Faulted
}
