using System.Text.Json;
using CodexMethods = CodeAlta.CodexAppServer.CodexMethods;

namespace CodeAlta.Codex;

public sealed partial class CodexClient
{
    /// <summary>Sends initialize to the app-server.</summary>
    /// <exception cref="CodexRpcException">The server rejects the call.</exception>
    /// <exception cref="IOException">The connection fails.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels the wait.</exception>
    /// <exception cref="TimeoutException">The request deadline expires.</exception>
    public Task<InitializeResponse> InitializeAsync(InitializeParams parameters, CancellationToken cancellationToken = default) => _connection.RequestAsync<InitializeParams, InitializeResponse>(CodexMethods.Initialize, parameters, cancellationToken);

    /// <summary>Sends account/read to the app-server.</summary>
    /// <exception cref="CodexRpcException">The server rejects the call.</exception>
    /// <exception cref="IOException">The connection fails.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels the wait.</exception>
    /// <exception cref="TimeoutException">The request deadline expires.</exception>
    public Task<GetAccountResponse> AccountReadAsync(GetAccountParams parameters, CancellationToken cancellationToken = default) => _connection.RequestAsync<GetAccountParams, GetAccountResponse>(CodexMethods.AccountRead, parameters, cancellationToken);

    /// <summary>Sends account/rateLimits/read to the app-server.</summary>
    /// <exception cref="CodexRpcException">The server rejects the call.</exception>
    /// <exception cref="IOException">The connection fails.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels the wait.</exception>
    /// <exception cref="TimeoutException">The request deadline expires.</exception>
    public Task<GetAccountRateLimitsResponse> AccountRateLimitsReadAsync(GetAccountRateLimitsParams parameters, CancellationToken cancellationToken = default) => _connection.RequestAsync<GetAccountRateLimitsParams, GetAccountRateLimitsResponse>(CodexMethods.AccountRateLimitsRead, parameters, cancellationToken);

    /// <summary>Sends model/list to the app-server.</summary>
    /// <exception cref="CodexRpcException">The server rejects the call.</exception>
    /// <exception cref="IOException">The connection fails.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels the wait.</exception>
    /// <exception cref="TimeoutException">The request deadline expires.</exception>
    public Task<ModelListResponse> ModelListAsync(ModelListParams parameters, CancellationToken cancellationToken = default) => _connection.RequestAsync<ModelListParams, ModelListResponse>(CodexMethods.ModelList, parameters, cancellationToken);

    /// <summary>Sends thread/start to the app-server.</summary>
    /// <exception cref="CodexRpcException">The server rejects the call.</exception>
    /// <exception cref="IOException">The connection fails.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels the wait.</exception>
    /// <exception cref="TimeoutException">The request deadline expires.</exception>
    public Task<ThreadStartResponse> ThreadStartAsync(ThreadStartParams parameters, CancellationToken cancellationToken = default) => _connection.RequestAsync<ThreadStartParams, ThreadStartResponse>(CodexMethods.ThreadStart, parameters, cancellationToken);

    /// <summary>Sends thread/resume to the app-server.</summary>
    /// <exception cref="CodexRpcException">The server rejects the call.</exception>
    /// <exception cref="IOException">The connection fails.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels the wait.</exception>
    /// <exception cref="TimeoutException">The request deadline expires.</exception>
    public Task<ThreadResumeResponse> ThreadResumeAsync(ThreadResumeParams parameters, CancellationToken cancellationToken = default) => _connection.RequestAsync<ThreadResumeParams, ThreadResumeResponse>(CodexMethods.ThreadResume, parameters, cancellationToken);

    /// <summary>Sends thread/read to the app-server.</summary>
    /// <exception cref="CodexRpcException">The server rejects the call.</exception>
    /// <exception cref="IOException">The connection fails.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels the wait.</exception>
    /// <exception cref="TimeoutException">The request deadline expires.</exception>
    public Task<ThreadReadResponse> ThreadReadAsync(ThreadReadParams parameters, CancellationToken cancellationToken = default) => _connection.RequestAsync<ThreadReadParams, ThreadReadResponse>(CodexMethods.ThreadRead, parameters, cancellationToken);

    /// <summary>Sends thread/list to the app-server.</summary>
    /// <exception cref="CodexRpcException">The server rejects the call.</exception>
    /// <exception cref="IOException">The connection fails.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels the wait.</exception>
    /// <exception cref="TimeoutException">The request deadline expires.</exception>
    public Task<ThreadListResponse> ThreadListAsync(ThreadListParams parameters, CancellationToken cancellationToken = default) => _connection.RequestAsync<ThreadListParams, ThreadListResponse>(CodexMethods.ThreadList, parameters, cancellationToken);

    /// <summary>Sends thread/inject_items to the app-server.</summary>
    /// <exception cref="CodexRpcException">The server rejects the call.</exception>
    /// <exception cref="IOException">The connection fails.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels the wait.</exception>
    /// <exception cref="TimeoutException">The request deadline expires.</exception>
    public Task<ThreadInjectItemsResponse> ThreadInjectItemsAsync(ThreadInjectItemsParams parameters, CancellationToken cancellationToken = default) => _connection.RequestAsync<ThreadInjectItemsParams, ThreadInjectItemsResponse>(CodexMethods.ThreadInjectItems, parameters, cancellationToken);

    /// <summary>Sends thread/turns/list to the app-server.</summary>
    /// <exception cref="CodexRpcException">The server rejects the call.</exception>
    /// <exception cref="IOException">The connection fails.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels the wait.</exception>
    /// <exception cref="TimeoutException">The request deadline expires.</exception>
    public Task<ThreadTurnsListResponse> ThreadTurnsListAsync(ThreadTurnsListParams parameters, CancellationToken cancellationToken = default) => _connection.RequestAsync<ThreadTurnsListParams, ThreadTurnsListResponse>(CodexMethods.ThreadTurnsList, parameters, cancellationToken);

    /// <summary>Sends thread/items/list to the app-server.</summary>
    /// <exception cref="CodexRpcException">The server rejects the call.</exception>
    /// <exception cref="IOException">The connection fails.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels the wait.</exception>
    /// <exception cref="TimeoutException">The request deadline expires.</exception>
    public Task<ThreadItemsListResponse> ThreadItemsListAsync(ThreadItemsListParams parameters, CancellationToken cancellationToken = default) => _connection.RequestAsync<ThreadItemsListParams, ThreadItemsListResponse>(CodexMethods.ThreadItemsList, parameters, cancellationToken);

    /// <summary>Sends thread/unsubscribe to the app-server.</summary>
    /// <exception cref="CodexRpcException">The server rejects the call.</exception>
    /// <exception cref="IOException">The connection fails.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels the wait.</exception>
    /// <exception cref="TimeoutException">The request deadline expires.</exception>
    public Task<ThreadUnsubscribeResponse> ThreadUnsubscribeAsync(ThreadUnsubscribeParams parameters, CancellationToken cancellationToken = default) => _connection.RequestAsync<ThreadUnsubscribeParams, ThreadUnsubscribeResponse>(CodexMethods.ThreadUnsubscribe, parameters, cancellationToken);

    /// <summary>Sends thread/compact/start to the app-server.</summary>
    /// <exception cref="CodexRpcException">The server rejects the call.</exception>
    /// <exception cref="IOException">The connection fails.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels the wait.</exception>
    /// <exception cref="TimeoutException">The request deadline expires.</exception>
    public Task<ThreadCompactStartResponse> ThreadCompactStartAsync(ThreadCompactStartParams parameters, CancellationToken cancellationToken = default) => _connection.RequestAsync<ThreadCompactStartParams, ThreadCompactStartResponse>(CodexMethods.ThreadCompactStart, parameters, cancellationToken);

    /// <summary>Sends thread/backgroundTerminals/list to the app-server.</summary>
    /// <exception cref="CodexRpcException">The server rejects the call.</exception>
    /// <exception cref="IOException">The connection fails.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels the wait.</exception>
    /// <exception cref="TimeoutException">The request deadline expires.</exception>
    public Task<ThreadBackgroundTerminalsListResponse> ThreadBackgroundTerminalsListAsync(ThreadBackgroundTerminalsListParams parameters, CancellationToken cancellationToken = default) => _connection.RequestAsync<ThreadBackgroundTerminalsListParams, ThreadBackgroundTerminalsListResponse>(CodexMethods.ThreadBackgroundTerminalsList, parameters, cancellationToken);

    /// <summary>Sends thread/backgroundTerminals/terminate to the app-server.</summary>
    /// <exception cref="CodexRpcException">The server rejects the call.</exception>
    /// <exception cref="IOException">The connection fails.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels the wait.</exception>
    /// <exception cref="TimeoutException">The request deadline expires.</exception>
    public Task<ThreadBackgroundTerminalsTerminateResponse> ThreadBackgroundTerminalsTerminateAsync(ThreadBackgroundTerminalsTerminateParams parameters, CancellationToken cancellationToken = default) => _connection.RequestAsync<ThreadBackgroundTerminalsTerminateParams, ThreadBackgroundTerminalsTerminateResponse>(CodexMethods.ThreadBackgroundTerminalsTerminate, parameters, cancellationToken);

    /// <summary>Sends turn/start to the app-server.</summary>
    /// <exception cref="CodexRpcException">The server rejects the call.</exception>
    /// <exception cref="IOException">The connection fails.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels the wait.</exception>
    /// <exception cref="TimeoutException">The request deadline expires.</exception>
    public Task<TurnStartResponse> TurnStartAsync(TurnStartParams parameters, CancellationToken cancellationToken = default) => _connection.RequestAsync<TurnStartParams, TurnStartResponse>(CodexMethods.TurnStart, parameters, cancellationToken);

    /// <summary>Sends turn/steer to the app-server.</summary>
    /// <exception cref="CodexRpcException">The server rejects the call.</exception>
    /// <exception cref="IOException">The connection fails.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels the wait.</exception>
    /// <exception cref="TimeoutException">The request deadline expires.</exception>
    public Task<TurnSteerResponse> TurnSteerAsync(TurnSteerParams parameters, CancellationToken cancellationToken = default) => _connection.RequestAsync<TurnSteerParams, TurnSteerResponse>(CodexMethods.TurnSteer, parameters, cancellationToken);

    /// <summary>Sends turn/interrupt to the app-server.</summary>
    /// <exception cref="CodexRpcException">The server rejects the call.</exception>
    /// <exception cref="IOException">The connection fails.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels the wait.</exception>
    /// <exception cref="TimeoutException">The request deadline expires.</exception>
    public Task<TurnInterruptResponse> TurnInterruptAsync(TurnInterruptParams parameters, CancellationToken cancellationToken = default) => _connection.RequestAsync<TurnInterruptParams, TurnInterruptResponse>(CodexMethods.TurnInterrupt, parameters, cancellationToken);

    /// <summary>Sends initialized to the app-server.</summary>
    public Task NotifyInitializedAsync(CancellationToken cancellationToken = default) => _connection.NotifyAsync("initialized", cancellationToken);

}
