// src/Basalt.Net/NetError.cs
using Brutal.RakNetApi;

namespace Basalt.Net;

public enum NetError
{
    None, PortInUse, PortZero, InvalidSocket, TooManyConnections, BindFailed,
    StartupFailed, BadHost, InvalidParameter, AlreadyConnected, AttemptInProgress,
    ConnectionFailed, ServerFull, Banned, WrongPassword, ProtocolMismatch, IpThrottled, Lost,
}

public static class NetErrorText
{
    public static string Describe(this NetError e) => e switch
    {
        NetError.None =>                "OK",
        NetError.PortInUse =>           "Port is already in use by another application",
        NetError.PortZero =>            "Port cannot be 0 for a server",
        NetError.InvalidSocket =>       "Invalid socket/address",
        NetError.TooManyConnections =>  "Too many connections during startup",
        NetError.BindFailed =>          "Failed to bind socket",
        NetError.StartupFailed =>       "Failed to start network thread",
        NetError.BadHost =>             "Failed to resolve host name",
        NetError.InvalidParameter =>    "Invalid connection parameters",
        NetError.AlreadyConnected =>    "Already connected to this address",
        NetError.AttemptInProgress =>   "Connection attempt already in progress",
        NetError.ConnectionFailed =>    "Server not responding",
        NetError.ServerFull =>          "Server is full",
        NetError.Banned =>              "You are blocked on the server",
        NetError.WrongPassword =>       "Incorrect password",
        NetError.ProtocolMismatch =>    "Protocol version mismatch",
        NetError.IpThrottled =>         "Too many connection attempts from this IP",
        NetError.Lost =>                "Connection lost",
        _ => e.ToString(),
    };

    internal static NetError From(StartupResult r) => r switch
    {
        StartupResult.RaknetStarted => NetError.None,
        StartupResult.SocketPortAlreadyInUse => NetError.PortInUse,
        StartupResult.PortCannotBeZero => NetError.PortZero,
        StartupResult.InvalidSocketDescriptors => NetError.InvalidSocket,
        StartupResult.InvalidMaxConnections => NetError.TooManyConnections,
        StartupResult.SocketFailedToBind => NetError.BindFailed,
        _ => NetError.StartupFailed,
    };

    internal static NetError From(ConnectionAttemptResult r) => r switch
    {
        ConnectionAttemptResult.ConnectionAttemptStarted => NetError.None,
        ConnectionAttemptResult.CannotResolveDomainName => NetError.BadHost,
        ConnectionAttemptResult.InvalidParameter => NetError.InvalidParameter,
        ConnectionAttemptResult.AlreadyConnectedToEndpoint => NetError.AlreadyConnected,
        ConnectionAttemptResult.ConnectionAttemptAlreadyInProgress => NetError.AttemptInProgress,
        _ => NetError.StartupFailed,
    };
}