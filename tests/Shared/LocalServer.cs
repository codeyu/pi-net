// Shared by all test projects, see Directory.Build.props.

using System.Net;
using System.Net.Sockets;

namespace PiNet.Tests;

internal static class LocalServer
{
    /// <summary>
    /// Start returns a server for HTTP that listens at a free port; its address is its only
    /// prefix. HttpListener cannot choose a port itself, and one that was free a moment ago
    /// can be taken by another test, so it tries again with the next.
    /// </summary>
    public static HttpListener Start()
    {
        for (var tries = 0; ; tries++)
        {
            int port;
            using (var probe = new TcpListener(IPAddress.Loopback, 0))
            {
                probe.Start();
                port = ((IPEndPoint)probe.LocalEndpoint).Port;
            }
            var server = new HttpListener();
            server.Prefixes.Add($"http://localhost:{port}/");
            try
            {
                server.Start();
                return server;
            }
            catch (HttpListenerException) when (tries < 20)
            {
                server.Close();
            }
        }
    }
}
