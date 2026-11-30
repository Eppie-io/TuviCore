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

using System.Security.Cryptography;
using Tuvi.SBBS.Client;

namespace Tuvi.Core.Dec.Sbbs.Impl
{
    internal sealed partial class SbbsDeliveryTransport
    {
        private sealed class Generation(SbbsSession session, CancellationToken stop) : IDisposable
        {
            internal SbbsSession Session { get; } = session;
            internal CancellationTokenSource Stop { get; } = CancellationTokenSource.CreateLinkedTokenSource(stop);
            internal Dictionary<ulong, ChannelReader> Channels { get; } = [];
            internal Task Sender { get; set; } = Task.CompletedTask;
            public void Dispose() => Stop.Dispose();
        }
        private sealed class ChannelReader(SbbsChannelSubscription subscription, string members, CancellationToken stop) : IDisposable
        {
            internal SbbsChannelSubscription Subscription { get; } = subscription;
            internal string Members { get; } = members;
            internal CancellationTokenSource Stop { get; } = CancellationTokenSource.CreateLinkedTokenSource(stop);
            internal Task Reader { get; set; } = Task.CompletedTask;
            public void Dispose() => Stop.Dispose();
        }
        private async Task<bool> HasWorkAsync(CancellationToken token)
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (Snapshot().Any(account => !account.Closing && account.Identity is not null))
                {
                    return true;
                }
            }
            finally
            {
                _gate.Release();
            }
            return (await _storage.ReadSbbsOutboxAsync(1, cancellationToken: token).ConfigureAwait(false)).Count != 0;
        }

        private async Task SuperviseAsync()
        {
            int endpoint = 0;
            while (!_stop.IsCancellationRequested)
            {
                Generation? generation = null;
                Exception? working = null;
                var cleanup = new List<Exception>();
                try
                {
                    if (!await HasWorkAsync(_stop.Token).ConfigureAwait(false))
                    {
                        await _changed.WaitAsync(_stop.Token).ConfigureAwait(false);
                        continue;
                    }
                    var session = await _createSession(_options.Nodes[endpoint++ % _options.Nodes.Count], _options.Session, _stop.Token).ConfigureAwait(false);
                    generation = new Generation(session, _stop.Token);
                    generation.Sender = SendOutboxAsync(generation);
                    await RunGenerationAsync(generation).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                {
                }
                catch (Exception error)
                {
                    working = error;
                    LastBackgroundError = error;
                }
                if (generation is not null)
                {
                    using (generation)
                    {
                        await CloseGenerationAsync(generation, cleanup).ConfigureAwait(false);
                    }
                }
                if (cleanup.Count != 0)
                {
                    _fatal = new AggregateException("Independent delivery cleanup failed.", cleanup);
                    LastBackgroundError = _fatal;
                    return;
                }
                if (working is ArgumentException)
                {
                    _fatal = working;
                    return;
                }
                if (!_stop.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(_options.ReconnectDelay, _options.TimeProvider, _stop.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (_stop.IsCancellationRequested)
                    {
                    }
                }
            }
        }

        private async Task RunGenerationAsync(Generation generation)
        {
            var token = generation.Stop.Token;
            while (!generation.Session.Completion.IsCompleted)
            {
                token.ThrowIfCancellationRequested();
                await RefreshChannelsAsync(generation).ConfigureAwait(false);
                foreach (var channel in generation.Channels.Values)
                {
                    if (channel.Reader.IsCompleted)
                    {
                        await channel.Reader.ConfigureAwait(false);
                        return;
                    }
                    if (channel.Subscription.Ready.IsFaulted)
                    {
                        await channel.Subscription.Ready.ConfigureAwait(false);
                        return;
                    }
                }
                if (generation.Sender.IsCompleted)
                {
                    await generation.Sender.ConfigureAwait(false);
                    return;
                }
                if (!await HasWorkAsync(token).ConfigureAwait(false))
                {
                    return;
                }

                using var wake = CancellationTokenSource.CreateLinkedTokenSource(token);
                var changed = _changed.WaitAsync(wake.Token);
                var delay = Task.Delay(_options.ReceivePumpRestartInterval, _options.TimeProvider, wake.Token);
                await Task.WhenAny(new[] { generation.Session.Completion, generation.Sender, changed, delay }.Concat(generation.Channels.Values.Select(channel => channel.Reader))).ConfigureAwait(false);
                await wake.CancelAsync().ConfigureAwait(false);
                try
                {
                    await changed.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (wake.IsCancellationRequested)
                {
                }
            }
            _ = generation.Session.Completion.Exception;
            LastBackgroundError = generation.Session.TerminalError;
        }

        private async Task RefreshChannelsAsync(Generation generation)
        {
            var token = generation.Stop.Token;
            await _gate.WaitAsync(token).ConfigureAwait(false);
            Dictionary<ulong, string> groups;
            try
            {
                groups = Snapshot().Where(account => !account.Closing && account.Identity is not null).GroupBy(account => account.Identity!.Address.Channel).ToDictionary(group => group.Key, group => string.Join("|", group.Select(account => account.Key).Order(StringComparer.Ordinal)));
            }
            finally
            {
                _gate.Release();
            }
            foreach (var entry in generation.Channels.ToArray())
            {
                if (!groups.TryGetValue(entry.Key, out string? members) || members != entry.Value.Members)
                {
                    var failures = new List<Exception>();
                    await entry.Value.Stop.CancelAsync().ConfigureAwait(false);
                    await CollectAsync(entry.Value.Reader, failures, entry.Value.Stop.Token, replayable: true).ConfigureAwait(false);
                    try
                    {
                        await entry.Value.Subscription.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception error) when (entry.Value.Subscription.IsIncludedInSessionShutdown)
                    {
                        _ = error;
                    }
                    entry.Value.Dispose();
                    generation.Channels.Remove(entry.Key);
                    ThrowFailures(failures);
                }
            }

            foreach (var group in groups)
            {
                if (generation.Channels.ContainsKey(group.Key))
                {
                    continue;
                }

                if (!generation.Session.TrySubscribe(group.Key, HistoryFloor(), out var subscription, token))
                {
                    continue;
                }

                var channel = new ChannelReader(subscription, group.Value, token);
                generation.Channels.Add(group.Key, channel);
                channel.Reader = ReceiveChannelAsync(generation, channel);
            }
        }

        private async Task ReceiveChannelAsync(Generation generation, ChannelReader channel)
        {
            var token = channel.Stop.Token;
            await using var reader = channel.Subscription.ReadMessagesAsync(token).GetAsyncEnumerator(token);
            while (await ReadNextAsync().ConfigureAwait(false))
            {
                var wire = reader.Current;
                await _gate.WaitAsync(token).ConfigureAwait(false);
                AccountState[] recipients;
                try
                {
                    recipients = Snapshot().Where(account => !account.Closing && account.Identity?.Address.Channel == wire.Channel).ToArray();
                }
                finally
                {
                    _gate.Release();
                }
                foreach (var account in recipients)
                {
                    AccountLease lease;
                    try
                    {
                        lease = Operation(account, token);
                    }
                    catch (ObjectDisposedException) when (account.Closing || _closed)
                    {
                        continue;
                    }
                    using (lease)
                    {
                        byte[]? plaintext = null;
                        try
                        {
                            if (!Tuvi.SBBS.Cryptography.BeamCrypto.TryDecrypt(account.Identity!.PrivateKey, wire.Ciphertext, out plaintext) || !TryDecode(plaintext, out string? hash))
                            {
                                continue;
                            }
                            var receivedAtUtc = _options.TimeProvider.GetUtcNow();
                            await PersistAsync(() => _storage.AddIncomingDeliveryAsync(account.Key, hash!, receivedAtUtc, lease.Token)).ConfigureAwait(false);
                            Signal(account.Changed);
                        }
                        catch (OperationCanceledException) when (account.Closing || _closed)
                        {
                            token.ThrowIfCancellationRequested();
                        }
                        finally
                        {
                            if (plaintext is not null)
                            {
                                CryptographicOperations.ZeroMemory(plaintext);
                            }
                        }
                    }
                }
            }

            async ValueTask<bool> ReadNextAsync()
            {
                try
                {
                    return await reader.MoveNextAsync().ConfigureAwait(false);
                }
                catch (Exception) when (generation.Session.Completion.IsFaulted || channel.Subscription.Completion.IsFaulted)
                {
                    return false;
                }
            }
        }

        private async Task CloseGenerationAsync(Generation generation, List<Exception> failures)
        {
            await CollectAsync(generation.Stop.CancelAsync(), failures).ConfigureAwait(false);
            foreach (var channel in generation.Channels.Values)
            {
                await CollectAsync(channel.Reader, failures, generation.Stop.Token, replayable: !_stop.IsCancellationRequested).ConfigureAwait(false);
            }

            generation.Session.RequestStop();
            await CollectAsync(generation.Sender, failures, generation.Stop.Token).ConfigureAwait(false);
            await CollectAsync(generation.Session.DisposeAsync().AsTask(), failures).ConfigureAwait(false);
            foreach (var channel in generation.Channels.Values)
            {
                channel.Dispose();
            }
        }
    }
}
