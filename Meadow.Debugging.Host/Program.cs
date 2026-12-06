/*---------------------------------------------------------------------------------------------
 *  Copyright (c) Microsoft Corporation. All rights reserved.
 *  Licensed under the MIT License. See License.txt in the project root for license information.
 *--------------------------------------------------------------------------------------------*/
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Meadow.Debugging.DAP.Session;
using Meadow.Debugging.DAP.Utilities;
using VsCodeMeadowUtil;

namespace VSCodeDebug
{
    internal class Program
    {
        const int DEFAULT_PORT = 4711;

        private static bool trace_requests;
        private static bool trace_responses;
        private static string? client_override;

        private static async Task Main(string[] argv)
        {
            if (argv.Length > 0 && argv[0] == "util")
            {
                UtilRunner.UtilMain(argv.ToList().Skip(1).ToArray());
                return;
            }

            int port = -1;

            // parse command line arguments
            foreach (var a in argv)
            {
                switch (a)
                {
                    case "--trace":
                        trace_requests = true;
                        break;
                    case "--trace=response":
                        trace_requests = true;
                        trace_responses = true;
                        break;
                    case "--server":
                        port = DEFAULT_PORT;
                        break;
                    default:
                        if (a.StartsWith("--server="))
                        {
                            if (!int.TryParse(a.Substring("--server=".Length), out port))
                            {
                                port = DEFAULT_PORT;
                            }
                        }
                        else if (a.StartsWith("--client="))
                        {
                            // vscode | vs | rider: forces the launch property keys instead of using the initialize clientID
                            client_override = a.Substring("--client=".Length);
                        }
                        else if (a.StartsWith("--log-file="))
                        {
                            DapLogger.LogFilePath = Environment.ExpandEnvironmentVariables(a.Substring("--log-file=".Length));
                        }
                        else if (a.StartsWith("--log-dir="))
                        {
                            // one new log per session in this folder, oldest ones removed (see DapLogger.CreateSessionLogPath)
                            try
                            {
                                DapLogger.LogFilePath = DapLogger.CreateSessionLogPath(a.Substring("--log-dir=".Length));
                            }
                            catch (Exception e)
                            {
                                Console.Error.WriteLine($"Unable to prepare the log folder: {e.Message}");
                            }
                        }
                        break;
                }
            }

            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("mono_debug_logfile")))
            {
                DapLogger.LogFilePath = Environment.GetEnvironmentVariable("mono_debug_logfile");
                trace_requests = true;
                trace_responses = true;
            }

            if (port > 0)
            {
                // TCP/IP server
                DapLogger.Log("waiting for debug protocol on port " + port);
                await RunServer(port);
            }
            else
            {
                // stdin/stdout
                DapLogger.Log("waiting for debug protocol on stdin/stdout");
                // stdout carries the protocol, so grab the raw stream first and send anything
                // the Meadow libraries print with Console.WriteLine to stderr instead.
                var protocolOut = Console.OpenStandardOutput();
                Console.SetOut(Console.Error);
                await RunSession(Console.OpenStandardInput(), protocolOut);
            }
        }

        private static async Task RunSession(Stream inputStream, Stream outputStream)
        {
            var debugSession = new MeadowDebugSession(client_override == null ? null : LaunchPropertyKeys.ForClient(client_override));
            debugSession.TRACE = trace_requests;
            debugSession.TRACE_RESPONSE = trace_responses;

            // IDEs end the adapter in different ways right after the disconnect response (VS Code stops the
            // process), so finish the cleanup (resume the device, stop the listener, release the port)
            // before exiting when we are told to stop, and record how the session ended.
            var registrations = RegisterShutdownSignals(debugSession);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => DapLogger.Log("[host] process exit");

            await debugSession.Start(inputStream, outputStream);
            DapLogger.Log("[host] protocol stream ended");

            // The cleanup normally started with the disconnect request; start it here if the client just went away.
            await debugSession.ShutdownAsync(TimeSpan.FromSeconds(8));
            DapLogger.Log("[host] cleanup finished, exiting");

            foreach (var registration in registrations)
            {
                registration.Dispose();
            }

            DapLogger.Close();
        }

        private static List<PosixSignalRegistration> RegisterShutdownSignals(MeadowDebugSession debugSession)
        {
            var registrations = new List<PosixSignalRegistration>();

            foreach (var signal in new[] { PosixSignal.SIGTERM, PosixSignal.SIGHUP, PosixSignal.SIGINT })
            {
                try
                {
                    registrations.Add(PosixSignalRegistration.Create(signal, context =>
                    {
                        // keep the process alive until the cleanup is done (bounded), then exit ourselves
                        context.Cancel = true;
                        DapLogger.Log("[host] received {0}", context.Signal);

                        Task.Run(async () =>
                        {
                            await debugSession.ShutdownAsync(TimeSpan.FromSeconds(8));
                            DapLogger.Log("[host] cleanup finished after {0}, exiting", signal);
                            DapLogger.Close();
                            Environment.Exit(0);
                        });
                    }));
                }
                catch (Exception e) when (e is PlatformNotSupportedException || e is ArgumentException)
                {
                    // not every platform supports every signal
                }
            }

            return registrations;
        }

        private static async Task RunServer(int port)
        {
            using var serverSocket = new TcpListener(IPAddress.Loopback, port);
            serverSocket.Start();

            while (true)
            {
                try
                {
                    var clientSocket = await serverSocket.AcceptSocketAsync();
                    if (clientSocket != null)
                    {
                        DapLogger.Log(">> Accepted connection from client");

                        try
                        {
                            using (var networkStream = new NetworkStream(clientSocket))
                            {
                                await RunSession(networkStream, networkStream);
                            }
                        }
                        catch (Exception e)
                        {
                            Console.Error.WriteLine("Exception during session:", e);
                        }
                        finally
                        {
                            if (clientSocket.Connected)
                            {
                                clientSocket.Shutdown(SocketShutdown.Both);
                            }
                            clientSocket.Close();
                            DapLogger.Log(">> Client connection closed");
                        }
                    }
                }
                catch (Exception e)
                {
                    Console.Error.WriteLine("Exception in server loop:", e);
                }
            }
        }
    }
}
