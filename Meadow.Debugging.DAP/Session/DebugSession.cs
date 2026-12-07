/*---------------------------------------------------------------------------------------------
 *  Copyright (c) Microsoft Corporation. All rights reserved.
 *  Licensed under the MIT License. See License.txt in the project root for license information.
 *--------------------------------------------------------------------------------------------*/
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Meadow.Debugging.DAP.Protocol;
using Meadow.Debugging.DAP.Utilities;

namespace Meadow.Debugging.DAP.Session
{
    /// <summary>
    /// Abstract base class for DAP debug sessions.
    /// Provides protocol handling and common functionality.
    /// </summary>
    public abstract class DebugSession : ProtocolServer
    {
        private bool _clientLinesStartAt1 = true;

        /// <summary>
        /// Whether the client declared support for progressStart/Update/End events.
        /// </summary>
        public bool ClientSupportsProgressReporting { get; private set; }

        /// <summary>
        /// Set when the client sent a disconnect request. The client already knows the session is over, so
        /// there is nothing left to announce with a terminated event.
        /// </summary>
        protected bool DisconnectRequested { get; private set; }
        // DAP default for pathFormat is 'path'.
        private bool _clientPathsAreURI = false;

        public DebugSession()
        {
        }

        public void SendResponse(Response response, dynamic? body = null)
        {
            if (body != null)
            {
                response.SetBody(body);
            }
            SendMessage(response);
        }

        public void SendErrorResponse(Response response, int id, string format, dynamic? arguments = null, bool user = true, bool telemetry = false)
        {
            var msg = new Message(id, format, arguments, user, telemetry);
            var message = DapUtilities.ExpandVariables(msg.format, msg.variables);
            response.SetErrorBody(message, new ErrorResponseBody(msg));
            SendMessage(response);
        }

        // Requests that must never wait behind other work (they end or inspect the session itself).
        private static readonly HashSet<string> ImmediateCommands = new HashSet<string> { "initialize", "disconnect", "pause" };

        private readonly object _queueLock = new object();
        private Task _queueTail = Task.CompletedTask;

        /// <summary>
        /// How long a queued request may run before it is answered with a timeout error.
        /// </summary>
        protected virtual int RequestTimeoutMs => 30000;

        /// <summary>
        /// Requests run on an ordered queue, off the read loop, so one slow or stuck debugger call can
        /// never prevent disconnect (or the next message) from being read. Order is preserved, which
        /// matters for setBreakpoints before configurationDone.
        /// </summary>
        protected override void DispatchRequest(string command, dynamic args, Response response)
        {
            if (ImmediateCommands.Contains(command))
            {
                ProcessRequest(command, args, response);
                return;
            }

            object? queuedArgs = args;
            lock (_queueLock)
            {
                _queueTail = _queueTail.ContinueWith(_ => RunQueuedAsync(command, queuedArgs, response), TaskScheduler.Default).Unwrap();
            }
        }

        /// <summary>
        /// Runs an action after every request queued so far has finished. Used for events that describe the
        /// outcome of a request, so the event can never reach the client before that request's response.
        /// </summary>
        protected void RunAfterQueuedRequests(Action action)
        {
            lock (_queueLock)
            {
                _queueTail = _queueTail.ContinueWith(_ =>
                {
                    try
                    {
                        action();
                    }
                    catch (Exception ex)
                    {
                        DapLogger.Log("Queued action failed: {0}", ex);
                    }
                }, TaskScheduler.Default);
            }
        }

        private async Task RunQueuedAsync(string command, object? args, Response response)
        {
            var work = Task.Run(() => { ProcessRequest(command, args, response); });
            var finished = await Task.WhenAny(work, Task.Delay(RequestTimeoutMs)).ConfigureAwait(false);
            if (finished != work)
            {
                DapLogger.Log("Request '{0}' timed out after {1} ms", command, RequestTimeoutMs);
                // Ignored if the handler answered in the meantime.
                SendErrorResponse(response, 1105, "request '{_request}' timed out", new { _request = command });
            }
        }

        private void ProcessRequest(string command, dynamic args, Response response)
        {
            if (args == null)
            {
                args = new { };
            }

            try
            {
                switch (command)
                {
                    case "initialize":
                        if (args.linesStartAt1 != null)
                        {
                            _clientLinesStartAt1 = (bool)args.linesStartAt1;
                        }
                        ClientSupportsProgressReporting = args.supportsProgressReporting != null && (bool)args.supportsProgressReporting;
                        var pathFormat = (string)args.pathFormat;
                        if (pathFormat != null)
                        {
                            switch (pathFormat)
                            {
                                case "uri":
                                    _clientPathsAreURI = true;
                                    break;
                                case "path":
                                    _clientPathsAreURI = false;
                                    break;
                                default:
                                    SendErrorResponse(response, 1015, "initialize: bad value '{_format}' for pathFormat", new { _format = pathFormat });
                                    return;
                            }
                        }
                        Initialize(response, args);
                        break;

                    case "launch":
                        // Some clients (Rider 2026.3) cannot declare progress support in initialize, so they ask here.
                        if (args.supportsProgressReporting != null && (bool)args.supportsProgressReporting)
                        {
                            ClientSupportsProgressReporting = true;
                        }

                        // Launch can take minutes (deploy), so it must not block the read loop:
                        // disconnect, pause and breakpoint requests have to stay serviceable.
                        _ = RunLaunchAsync(response, args);
                        break;

                    case "configurationDone":
                        ConfigurationDone(response, args);
                        break;

                    case "attach":
                        Attach(response, args);
                        break;

                    case "disconnect":
                        DisconnectRequested = true;
                        Disconnect(response, args).GetAwaiter().GetResult();
                        break;

                    case "next":
                        Next(response, args);
                        break;

                    case "continue":
                        Continue(response, args);
                        break;

                    case "stepIn":
                        StepIn(response, args);
                        break;

                    case "stepOut":
                        StepOut(response, args);
                        break;

                    case "pause":
                        Pause(response, args);
                        break;

                    case "stackTrace":
                        StackTrace(response, args);
                        break;

                    case "scopes":
                        Scopes(response, args);
                        break;

                    case "variables":
                        Variables(response, args);
                        break;

                    case "source":
                        Source(response, args);
                        break;

                    case "threads":
                        Threads(response, args);
                        break;

                    case "setBreakpoints":
                        SetBreakpoints(response, args);
                        break;

                    case "setFunctionBreakpoints":
                        SetFunctionBreakpoints(response, args);
                        break;

                    case "setExceptionBreakpoints":
                        SetExceptionBreakpoints(response, args);
                        break;

                    case "evaluate":
                        Evaluate(response, args);
                        break;

                    default:
                        SendErrorResponse(response, 1014, "unrecognized request: {_request}", new { _request = command });
                        break;
                }
            }
            catch (Exception e)
            {
                DapLogger.Log(">>> DISPATCH CATCH: {0} threw {1}: {2}", command, e.GetType().Name, e.Message);
                SendErrorResponse(response, 1104, "error while processing request '{_request}' (exception: {_exception})", new { _request = command, _exception = e.Message });
            }

            if (command == "disconnect")
            {
                Stop();
            }
        }

        private async Task RunLaunchAsync(Response response, dynamic args)
        {
            try
            {
                await Launch(response, args).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                DapLogger.Log("LAUNCH EXCEPTION: {0}: {1}", ex.GetType().Name, ex.Message);
                // Ignored by SendMessage if Launch already responded.
                SendErrorResponse(response, 3002, "Launch failed: {_reason}", new { _reason = ex.Message });
            }
        }

        public virtual void ConfigurationDone(Response response, dynamic arguments)
        {
            SendResponse(response);
        }

        public abstract void Initialize(Response response, dynamic args);

        public abstract Task Launch(Response response, dynamic arguments);

        public abstract void Attach(Response response, dynamic arguments);

        public abstract Task Disconnect(Response response, dynamic arguments);

        public virtual void SetFunctionBreakpoints(Response response, dynamic arguments)
        {
            // Not supported: still answer, otherwise the client waits forever.
            SendResponse(response, new SetBreakpointsResponseBody());
        }

        public virtual void SetExceptionBreakpoints(Response response, dynamic arguments)
        {
            SendResponse(response);
        }

        public abstract void SetBreakpoints(Response response, dynamic arguments);

        public abstract void Continue(Response response, dynamic arguments);

        public abstract void Next(Response response, dynamic arguments);

        public abstract void StepIn(Response response, dynamic arguments);

        public abstract void StepOut(Response response, dynamic arguments);

        public abstract void Pause(Response response, dynamic arguments);

        public abstract void StackTrace(Response response, dynamic arguments);

        public abstract void Scopes(Response response, dynamic arguments);

        public abstract void Variables(Response response, dynamic arguments);

        public abstract void Source(Response response, dynamic arguments);

        public abstract void Threads(Response response, dynamic arguments);

        public abstract void Evaluate(Response response, dynamic arguments);

        // protected

        protected int ConvertDebuggerLineToClient(int line)
        {
            return _clientLinesStartAt1 ? line : line - 1;
        }

        protected int ConvertClientLineToDebugger(int line)
        {
            return _clientLinesStartAt1 ? line : line + 1;
        }

        protected string? ConvertDebuggerPathToClient(string path)
        {
            if (_clientPathsAreURI)
            {
                try
                {
                    var uri = new System.Uri(path);
                    return uri.AbsoluteUri;
                }
                catch
                {
                    return null;
                }
            }
            else
            {
                return path;
            }
        }

        protected string? ConvertClientPathToDebugger(string? clientPath)
        {
            if (clientPath == null)
            {
                return null;
            }

            if (_clientPathsAreURI)
            {
                if (Uri.IsWellFormedUriString(clientPath, UriKind.Absolute))
                {
                    Uri uri = new Uri(clientPath);
                    return uri.LocalPath;
                }
                // Not a URI: some clients send plain paths regardless of pathFormat.
                return clientPath;
            }
            else
            {
                return clientPath;
            }
        }
    }
}
