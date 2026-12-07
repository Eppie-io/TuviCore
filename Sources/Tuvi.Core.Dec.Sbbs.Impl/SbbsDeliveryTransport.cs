// ---------------------------------------------------------------------------- //
//                                                                              //
//   Copyright 2026 Eppie (https://eppie.io)                                    //
//                                                                              //
//   Licensed under the Apache License, Version 2.0 (the "License"),            //
//   you may not use this file except in compliance with the License.           //
//   You may obtain a copy of the License at                                    //
//                                                                              //
//       http://www.apache.org/licenses/LICENSE-2.0                             //
//                                                                              //
//   Unless required by applicable law or agreed to in writing, software        //
//   distributed under the License is distributed on an "AS IS" BASIS,          //
//   WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.   //
//   See the License for the specific language governing permissions and        //
//   limitations under the License.                                             //
//                                                                              //
// ---------------------------------------------------------------------------- //

using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Tuvi.Core.DataStorage;
using Tuvi.Core.Entities;
using Tuvi.Core.Logging;
using Tuvi.SBBS.Client;
using Tuvi.SBBS.Cryptography;
using Tuvi.SBBS.Mining;
using Tuvi.SBBS.Transport;

namespace Tuvi.Core.Dec.Sbbs.Impl
{
    /// <summary>Borrowed Core storage, owned sessions/keys. Incoming durability starts at the reference transaction.</summary>
    internal sealed partial class SbbsDeliveryTransport : IAsyncDisposable
    {
        private const int PageSize = 64;
        private readonly SbbsDeliveryOptions _options;
        private readonly IDecDeliveryStorage _storage;
        private readonly Func<Account, CancellationToken, Task<SbbsIdentity>> _identity;
        private readonly Func<string, SbbsAddress> _address;
        private readonly Func<BeamNodeEndpoint, SbbsSessionOptions, CancellationToken, Task<SbbsSession>> _createSession;
        private readonly SbbsPowMiner _miner;
        private readonly object _lifecycle = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly SemaphoreSlim _changed = new(0, 1);
        private readonly SemaphoreSlim _outboxChanged = new(0, 1);
        private readonly Dictionary<string, AccountState> _accounts = new(StringComparer.Ordinal);
        private Task? _supervisor;
        private Task? _disposal;
        private volatile bool _closed;
        private Exception? _fatal;
        private long _outboxCursor;
        private long _outboxUpperSequence;
        internal Exception? LastBackgroundError { get; private set; }
        internal bool IsDrained { get; private set; }
        private static ILogger Logger => LoggingExtension.LoggerFactory?.CreateLogger(nameof(SbbsDeliveryTransport)) ?? NullLogger.Instance;
        private static readonly Action<ILogger, Exception?> EnqueueWarning = LoggerMessage.Define(LogLevel.Warning, new EventId(1, "SbbsEnqueueAfterHttps"), "HTTPS publication succeeded; optional SBBS enqueue failed.");
        private static readonly Action<ILogger, Exception?> ListWarning = LoggerMessage.Define(LogLevel.Warning, new EventId(2, "WebIndexUnavailable"), "HTTPS discovery is unavailable; reading the existing reference journal.");
        private sealed record SbbsReference(int Version, string EnvelopeHash);

        [JsonSerializable(typeof(SbbsReference), GenerationMode = JsonSourceGenerationMode.Serialization)]
        private sealed partial class SbbsJsonContext : JsonSerializerContext
        {
        }

        private sealed class AccountState(Account account)
        {
            internal Account Account { get; } = account;
            internal string Key { get; } = AccountKey(account);
            internal CancellationTokenSource Stop { get; } = new();
            internal TaskCompletionSource Drained { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal SemaphoreSlim Changed { get; } = new(0, 1);
            internal SbbsIdentity? Identity;
            internal volatile bool Closing;
            internal int Operations;
            internal Task? Closure;
        }
        private sealed class AccountLease(SbbsDeliveryTransport owner, AccountState account, CancellationTokenSource stop) : IDisposable
        {
            internal CancellationToken Token => stop.Token;
            public void Dispose()
            {
                stop.Dispose();
                lock (owner._lifecycle)
                {
                    if (--account.Operations == 0 && account.Closing)
                    {
                        account.Drained.TrySetResult();
                    }
                }
            }
        }
        internal SbbsDeliveryTransport(SbbsDeliveryOptions options, IDecDeliveryStorage storage,
            Func<Account, CancellationToken, Task<SbbsIdentity>> identity, Func<string, SbbsAddress> address,
            Func<BeamNodeEndpoint, SbbsSessionOptions, CancellationToken, Task<SbbsSession>>? sessionFactory = null)
        {
            options.Validate();
            _options = options;
            _storage = storage;
            _identity = identity;
            _address = address;
            _createSession = sessionFactory ?? SbbsSession.ConnectAsync;
            _miner = new SbbsPowMiner(workerCount: options.MiningThreads, capacity: 1);
        }

        internal IDecDeliveryTransport ForAccount(Account account, IDecDeliveryTransport web)
        {
            ArgumentNullException.ThrowIfNull(account);
            ArgumentNullException.ThrowIfNull(web);
            lock (_lifecycle)
            {
                Check();
                string key = AccountKey(account);
                if (!_accounts.TryGetValue(key, out var state) || state.Closure?.IsCompletedSuccessfully == true)
                {
                    _accounts[key] = state = new AccountState(account);
                }

                ObjectDisposedException.ThrowIf(state.Closing, state);
                return new AccountScope(this, state, web);
            }
        }

        internal async Task StartAsync(CancellationToken token = default)
        {
            Check();
            token.ThrowIfCancellationRequested();
            // Unlock examines accepted work even when no source account remains. Empty profiles do not dial Beam.
            if ((await _storage.ReadSbbsOutboxAsync(1, cancellationToken: token).ConfigureAwait(false)).Count != 0)
            {
                StartNetwork();
            }
        }

        private void StartNetwork()
        {
            lock (_lifecycle)
            {
                Check();
                _supervisor ??= Task.Run(SuperviseAsync);
            }
            Signal(_changed);
        }

        private AccountLease Operation(AccountState state, CancellationToken token)
        {
            lock (_lifecycle)
            {
                Check();
                ObjectDisposedException.ThrowIf(state.Closing, state);
                var stop = CancellationTokenSource.CreateLinkedTokenSource(token, state.Stop.Token, _stop.Token);
                state.Operations++;
                return new AccountLease(this, state, stop);
            }
        }

        private async Task RegisterAsync(AccountState state, CancellationToken token)
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                Check();
                if (state.Identity is null)
                {
                    var identity = await _identity(state.Account, token).ConfigureAwait(false);
                    try
                    {
                        await _storage.BindDeliveryMailboxAsync(state.Key, identity.Address.ToString(), token).ConfigureAwait(false);
                        state.Identity = identity;
                    }
                    catch
                    {
                        identity.Dispose();
                        throw;
                    }
                }
            }
            finally
            {
                _gate.Release();
            }
            StartNetwork();
        }
        private sealed class AccountScope(SbbsDeliveryTransport owner, AccountState account, IDecDeliveryTransport web) : IDecDeliveryTransport
        {
            private bool _disposed;
            public async Task SendAsync(string recipientPublicKey, string envelopeHash, CancellationToken cancellationToken = default)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                using var operation = owner.Operation(account, cancellationToken);
                ValidateHash(envelopeHash);
                await web.SendAsync(recipientPublicKey, envelopeHash, operation.Token).ConfigureAwait(false);
                try
                {
                    var address = owner._address(recipientPublicKey);
                    byte[] reference = JsonSerializer.SerializeToUtf8Bytes(
                        new SbbsReference(1, envelopeHash), SbbsJsonContext.Default.SbbsReference);
                    try
                    {
                        operation.Token.ThrowIfCancellationRequested();
                        byte[] ciphertext = BeamCrypto.Encrypt(address, reference);
                        await owner._storage.EnqueueSbbsAsync(new StoredSbbsOutbox { Id = SbbsMessageId.Compute(address.Channel, ciphertext).ToBytes(), Channel = address.Channel, Ciphertext = ciphertext, Nonce = ReadOnlyMemory<byte>.Empty, Status = SbbsOutboxStatus.QueuedLocally }, operation.Token).ConfigureAwait(false);
                        Signal(owner._outboxChanged);
                        owner.StartNetwork();
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(reference);
                    }
                }
                catch (Exception error)
                {
                    EnqueueWarning(Logger, error);
                }
            }

            public async Task<IEnumerable<string>> ReadPendingAsync(CancellationToken cancellationToken = default)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                using var operation = owner.Operation(account, cancellationToken);
                await owner.RegisterAsync(account, operation.Token).ConfigureAwait(false);
                using (var timeout = new CancellationTokenSource(owner._options.WebListTimeout, owner._options.TimeProvider))
                {
                    using (var stop = CancellationTokenSource.CreateLinkedTokenSource(operation.Token, timeout.Token))
                    {
                        try
                        {
                            var references = await web.ReadPendingAsync(stop.Token).ConfigureAwait(false);
                            var receivedAtUtc = owner._options.TimeProvider.GetUtcNow();
                            foreach (string hash in references.Where(DecDeliveryReferenceValidation.IsValidEnvelopeHash).Distinct(StringComparer.Ordinal))
                            {
                                await owner._storage.AddIncomingDeliveryAsync(account.Key, hash, receivedAtUtc, operation.Token).ConfigureAwait(false);
                            }
                        }
                        catch (OperationCanceledException error) when (!operation.Token.IsCancellationRequested)
                        {
                            ListWarning(Logger, error);
                        }
                        catch (DecDiscoveryException error)
                        {
                            ListWarning(Logger, error);
                        }
                    }
                }

                operation.Token.ThrowIfCancellationRequested();
                var pending = await owner.PendingAsync(account, operation.Token).ConfigureAwait(false);
                if (pending.Count == 0 && owner._options.ReceiveWait > TimeSpan.Zero)
                {
                    await owner.WaitSignalAsync(account.Changed, owner._options.ReceiveWait, operation.Token).ConfigureAwait(false);
                    pending = await owner.PendingAsync(account, operation.Token).ConfigureAwait(false);
                }
                return pending;
            }

            public void Dispose()
            {
                _disposed = true;
                web.Dispose();
            }
        }
        private async Task<IReadOnlyList<string>> PendingAsync(AccountState account, CancellationToken token) =>
            (await _storage.ReadDueDeliveryReferencesAsync(account.Key, _options.TimeProvider.GetUtcNow(), PageSize, token).ConfigureAwait(false)).Select(row => row.EnvelopeHash).ToArray();

        internal Task CloseAccountAsync(Account account, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            lock (_lifecycle)
            {
                return _accounts.TryGetValue(AccountKey(account), out var state) ? CloseLocked(state) : Task.CompletedTask;
            }
        }

        private Task CloseLocked(AccountState account)
        {
            account.Closing = true;
            if (account.Operations == 0)
            {
                account.Drained.TrySetResult();
            }

            return account.Closure ??= Task.Run(async () =>
                        {
                            var failures = new List<Exception>();
                            await CollectAsync(account.Stop.CancelAsync(), failures).ConfigureAwait(false);
                            Signal(_changed);
                            await account.Drained.Task.ConfigureAwait(false);
                            await _gate.WaitAsync().ConfigureAwait(false);
                            try
                            {
                                account.Identity?.Dispose();
                                account.Identity = null;
                            }
                            finally
                            {
                                _gate.Release();
                                account.Stop.Dispose();
                                account.Changed.Dispose();
                            }
                            ThrowFailures(failures);
                        });
        }

        internal Task StopAsync() => DisposeAsync().AsTask();

        public ValueTask DisposeAsync()
        {
            lock (_lifecycle)
            {
                if (_disposal is null)
                {
                    _closed = true;
                    _disposal = Task.Run(DisposeCoreAsync);
                }
                return new(_disposal);
            }
        }

        private async Task DisposeCoreAsync()
        {
            var failures = new List<Exception>();
            await CollectAsync(_stop.CancelAsync(), failures).ConfigureAwait(false);
            Task[] accounts;
            lock (_lifecycle)
            {
                accounts = _accounts.Values.Select(CloseLocked).ToArray();
            }

            foreach (var closing in accounts)
            {
                await CollectAsync(closing, failures).ConfigureAwait(false);
            }

            if (_supervisor is not null)
            {
                await CollectAsync(_supervisor, failures).ConfigureAwait(false);
            }

            await CollectAsync(_miner.DisposeAsync().AsTask(), failures).ConfigureAwait(false);
            IsDrained = true;
            _gate.Dispose();
            _changed.Dispose();
            _outboxChanged.Dispose();
            _stop.Dispose();
            if (_fatal is not null)
            {
                failures.Add(_fatal);
            }

            ThrowFailures(failures);
        }

        private ulong HistoryFloor() => (ulong)Math.Max(0, _options.TimeProvider.GetUtcNow().ToUnixTimeSeconds() - (long)_options.InitialHistory.TotalSeconds);

        private static string AccountKey(Account account) => account.Email?.Address?.ToUpperInvariant() ?? throw new ArgumentException("Account email is required.", nameof(account));

        private static void ValidateHash(string hash)
        {
            if (!DecDeliveryReferenceValidation.IsValidEnvelopeHash(hash))
            {
                throw new ArgumentException("Invalid envelope hash.", nameof(hash));
            }
        }

        private static bool TryDecode(byte[] bytes, out string? hash)
        {
            hash = null;
            if (bytes.Length is 0 or > DecDeliveryReferenceValidation.MaximumPayloadBytes)
            {
                return false;
            }

            try
            {
                using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 4 });
                var root = json.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("Version", out var version) || !version.TryGetInt32(out int value) || value != 1 || !root.TryGetProperty("EnvelopeHash", out var envelope) || envelope.ValueKind != JsonValueKind.String)
                {
                    return false;
                }

                hash = envelope.GetString();
                return DecDeliveryReferenceValidation.IsValidEnvelopeHash(hash);
            }
            catch (JsonException)
            {
                return false;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        private AccountState[] Snapshot()
        {
            lock (_lifecycle)
            {
                return _accounts.Values.ToArray();
            }
        }

        private void Check()
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_fatal is not null)
            {
                ExceptionDispatchInfo.Capture(_fatal).Throw();
            }
        }

        private async Task WaitSignalAsync(SemaphoreSlim signal, TimeSpan period, CancellationToken token)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var deadline = new CancellationTokenSource(period, _options.TimeProvider);
            using var registration = deadline.Token.Register(stop.Cancel);
            try
            {
                await signal.WaitAsync(stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
            }
        }

        private static void Signal(SemaphoreSlim signal)
        {
            try
            {
                signal.Release();
            }
            catch (SemaphoreFullException)
            {
            }
        }

        private static bool OwnCancellation(OperationCanceledException error, CancellationToken token) => token.IsCancellationRequested && error.CancellationToken == token;
        private sealed class PersistenceFailureException(Exception error) : Exception("Core delivery persistence failed.", error);
        private static async Task<T> PersistAsync<T>(Func<Task<T>> action)
        {
            try
            {
                return await action().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception error)
            {
                throw new PersistenceFailureException(error);
            }
        }

        private static Task PersistAsync(Func<Task> action) => PersistAsync(async () =>
        {
            await action().ConfigureAwait(false);
            return true;
        });

        private static async Task CollectAsync(Task task, List<Exception> failures, CancellationToken token = default, bool replayable = false)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (PersistenceFailureException) when (replayable)
            {
                // The incomplete reference is recovered by replay.
            }
            catch (Exception error)
            {
                failures.Add(error);
            }
        }

        private static void ThrowFailures(List<Exception> failures)
        {
            if (failures.Count == 1)
            {
                ExceptionDispatchInfo.Capture(failures[0]).Throw();
            }

            if (failures.Count > 1)
            {
                throw new AggregateException("Delivery cleanup failed.", failures);
            }
        }
    }
}
