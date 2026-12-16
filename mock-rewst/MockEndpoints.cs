using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using TnSelfHealing.Api;

/// <summary>The Rewst webhook contracts from docs/build-spec.md, backed by <see cref="MockState"/>.</summary>
public static class MockEndpoints
{
    private const int MaxOutputLength = 4_000;
    private static readonly string[] PrinterActions = ["printer.queue", "printer.readd"];

    public static void MapMockRewst(this IEndpointRouteBuilder app)
    {
        app.MapPost("/health", (HttpContext http, MockState state) =>
            Authenticated(http, state, _ => Json(new OkResponse(true), RewstJsonContext.Default.OkResponse)));

        Map(app, "/manifest", RewstJsonContext.Default.ManifestRequest, (state, _, _) =>
            Json(state.ReadManifest(), RewstJsonContext.Default.ManifestResponse));

        Map(app, "/session/start", RewstJsonContext.Default.SessionStartRequest, StartSession);
        Map(app, "/session/step", RewstJsonContext.Default.SessionStepRequest, PostStep);
        Map(app, "/session/action", RewstJsonContext.Default.SessionActionRequest, StartAction);
        Map(app, "/session/action/status", RewstJsonContext.Default.SessionActionStatusRequest, GetActionStatus);
        Map(app, "/session/close", RewstJsonContext.Default.SessionCloseRequest, CloseSession);

        app.MapPost("/_mock/logmein-session", (LogMeInSessionRequest request, MockState state) =>
            Results.Json(StartLogMeInSession(state, request), MockJsonContext.Default.LogMeInSessionResponse));

        app.MapGet("/_mock/sessions", (MockState state) =>
            Results.Json(state.Snapshot(), MockJsonContext.Default.ListSessionRecord));
    }

    private static IResult StartSession(MockState state, MockDevice device, SessionStartRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.RequestId))
        {
            return BadRequest("requestId is required");
        }

        if (!state.ReadManifest().Playbooks.Any(p => p.Id == request.PlaybookId))
        {
            return BadRequest("unknown playbookId");
        }

        var now = state.Clock.GetUtcNow();
        lock (state.Gate)
        {
            // A repeated requestId is a retry or a replay: return the original, count nothing.
            if (device.StartsByRequestId.TryGetValue(request.RequestId, out var original))
            {
                return Json(new SessionStartResponse(original.SessionId, original.TicketId), RewstJsonContext.Default.SessionStartResponse);
            }

            // Limits count at arrival, never at occurredAt: the token is readable by the user, so a
            // device-supplied time must not decide whether a call is over the limit.
            device.Starts.RemoveAll(t => t <= now.AddDays(-1));

            // A device that reaches the daily cap is disabled; spec: reviewed by a person before re-enabling.
            if (device.Starts.Count >= MockState.MaxSessionsPerDay)
            {
                device.Disabled = true;
                return Results.StatusCode(StatusCodes.Status401Unauthorized);
            }

            if (device.Starts.Count(t => t > now.AddHours(-1)) >= MockState.MaxSessionsPerHour)
            {
                return Results.StatusCode(StatusCodes.Status429TooManyRequests);
            }

            device.Starts.Add(now);
            var session = new SessionRecord
            {
                SessionId = Guid.NewGuid().ToString("N")[..12],
                TicketId = state.NextTicketId(),
                Company = device.Company,
                PlaybookId = request.PlaybookId,
                Description = request.Description,
                User = request.User,
                Hostname = request.Hostname,
                CreatedAt = now,
                OccurredAt = request.OccurredAt,
            };
            state.Sessions[session.SessionId] = session;
            device.StartsByRequestId[request.RequestId] = session;
            return Json(new SessionStartResponse(session.SessionId, session.TicketId), RewstJsonContext.Default.SessionStartResponse);
        }
    }

    /// <summary>
    /// The new first step of the Rewst LogMeIn workflow: join an open Self Healing ticket for the same
    /// company and contact email from the last 30 minutes, else create a ticket. A ticket's age counts from
    /// its occurredAt when it has one, because an offline run's ticket is created only at replay. Only a
    /// fixed outcome closes the ticket; escalated and abandoned sessions leave it open, which is the case
    /// this step exists for.
    /// </summary>
    private static LogMeInSessionResponse StartLogMeInSession(MockState state, LogMeInSessionRequest request)
    {
        var now = state.Clock.GetUtcNow();
        lock (state.Gate)
        {
            // Without an email the only possible key is the company, which would merge different users.
            var existing = string.IsNullOrWhiteSpace(request.Email) ? null : state.Sessions.Values
                .Where(s => s.Outcome != SessionOutcome.Fixed
                    && s.Company == request.Company
                    && string.Equals(s.User?.Email, request.Email, StringComparison.OrdinalIgnoreCase)
                    && now - (s.OccurredAt ?? s.CreatedAt) <= MockState.LogMeInDuplicateWindow)
                .OrderByDescending(s => s.OccurredAt ?? s.CreatedAt)
                .FirstOrDefault();
            return existing is null
                ? new LogMeInSessionResponse(state.NextTicketId(), false)
                : new LogMeInSessionResponse(existing.TicketId, true);
        }
    }

    private static IResult PostStep(MockState state, MockDevice device, SessionStepRequest request)
    {
        lock (state.Gate)
        {
            if (!TryGetOpenSession(state, device, request.SessionId, out var session, out var error))
            {
                return error;
            }

            var output = request.Output ?? "";
            session.Steps.Add(new StepRecord
            {
                Step = request.Step,
                Status = request.Status,
                Output = output.Length > MaxOutputLength ? output[..MaxOutputLength] : output,
                OccurredAt = request.OccurredAt,
            });
            return Json(new OkResponse(true), RewstJsonContext.Default.OkResponse);
        }
    }

    private static IResult StartAction(MockState state, MockDevice device, SessionActionRequest request)
    {
        lock (state.Gate)
        {
            if (!TryGetOpenSession(state, device, request.SessionId, out var session, out var error))
            {
                return error;
            }

            var refusal = ValidateAction(state, device, request);
            if (refusal is not null)
            {
                return BadRequest(refusal);
            }

            var action = new ActionRecord
            {
                RunId = Guid.NewGuid().ToString("N")[..12],
                Action = request.Action,
                Params = request.Params,
                OccurredAt = request.OccurredAt,
            };
            session.Actions.Add(action);
            return Json(new SessionActionResponse(action.RunId), RewstJsonContext.Default.SessionActionResponse);
        }
    }

    private static string? ValidateAction(MockState state, MockDevice device, SessionActionRequest request)
    {
        if (!PrinterActions.Contains(request.Action))
        {
            return "action is not on the allowlist";
        }

        var parameters = request.Params ?? [];
        if (request.Action == "printer.queue")
        {
            return parameters.Count == 0 ? null : "printer.queue takes no params";
        }

        if (parameters.Count != 1 || !parameters.TryGetValue("printer", out var printer))
        {
            return "printer.readd takes exactly one param, printer";
        }

        return state.PrintersFor(device.Company).Contains(printer) ? null : "printer is not in the company's records";
    }

    private static IResult GetActionStatus(MockState state, MockDevice device, SessionActionStatusRequest request)
    {
        lock (state.Gate)
        {
            var action = state.Sessions.Values
                .Where(s => s.Company == device.Company)
                .SelectMany(s => s.Actions)
                .FirstOrDefault(a => a.RunId == request.RunId);
            if (action is null)
            {
                return Results.StatusCode(StatusCodes.Status404NotFound);
            }

            action.Polls++;
            var response = action.Polls == 1
                ? new SessionActionStatusResponse(ActionState.Pending)
                : state.IsFailingAction(action.Action)
                    ? new SessionActionStatusResponse(ActionState.Failed, "mock action failed")
                    : new SessionActionStatusResponse(ActionState.Success, "mock action completed");
            return Json(response, RewstJsonContext.Default.SessionActionStatusResponse);
        }
    }

    private static IResult CloseSession(MockState state, MockDevice device, SessionCloseRequest request)
    {
        lock (state.Gate)
        {
            if (!TryGetOpenSession(state, device, request.SessionId, out var session, out var error))
            {
                return error;
            }

            session.Closed = true;
            session.Outcome = request.Outcome;
            session.DurationSec = request.DurationSec;
            session.ClosedOccurredAt = request.OccurredAt;
            return Json(new OkResponse(true), RewstJsonContext.Default.OkResponse);
        }
    }

    /// <summary>Finds a session of the caller's own company; unknown is 404, already closed is 400.</summary>
    private static bool TryGetOpenSession(
        MockState state,
        MockDevice device,
        string sessionId,
        out SessionRecord session,
        out IResult error)
    {
        session = null!;
        if (!state.Sessions.TryGetValue(sessionId ?? "", out var found) || found.Company != device.Company)
        {
            error = Results.StatusCode(StatusCodes.Status404NotFound);
            return false;
        }

        if (found.Closed)
        {
            error = BadRequest("session is already closed");
            return false;
        }

        session = found;
        error = null!;
        return true;
    }

    private static void Map<TRequest>(
        IEndpointRouteBuilder app,
        string path,
        JsonTypeInfo<TRequest> requestType,
        Func<MockState, MockDevice, TRequest, IResult> handler)
        where TRequest : class
    {
        app.MapPost(path, async (HttpContext http, MockState state) =>
        {
            var device = state.Authenticate(http.Request.Headers[RewstClient.DeviceHeader]);
            if (device is null)
            {
                return Results.StatusCode(StatusCodes.Status401Unauthorized);
            }

            TRequest? body;
            try
            {
                body = await http.Request.ReadFromJsonAsync(requestType, http.RequestAborted);
            }
            catch (JsonException)
            {
                return BadRequest("malformed JSON body");
            }

            return body is null ? BadRequest("missing JSON body") : handler(state, device, body);
        });
    }

    private static IResult Authenticated(HttpContext http, MockState state, Func<MockDevice, IResult> handler)
    {
        var device = state.Authenticate(http.Request.Headers[RewstClient.DeviceHeader]);
        return device is null ? Results.StatusCode(StatusCodes.Status401Unauthorized) : handler(device);
    }

    private static IResult Json<T>(T value, JsonTypeInfo<T> type) => Results.Json(value, type);

    private static IResult BadRequest(string reason) =>
        Results.Text(reason, "text/plain", statusCode: StatusCodes.Status400BadRequest);
}
