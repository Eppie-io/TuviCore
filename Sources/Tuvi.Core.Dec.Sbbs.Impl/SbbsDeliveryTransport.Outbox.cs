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

using Tuvi.SBBS.Client;
using Tuvi.SBBS.Mining;
using System.Runtime.ExceptionServices;
using Tuvi.Core.DataStorage;

namespace Tuvi.Core.Dec.Sbbs.Impl
{
    internal sealed partial class SbbsDeliveryTransport
    {
        private async Task SendOutboxAsync(Generation generation)
        {
            var token = generation.Stop.Token;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (_outboxUpperSequence == 0)
                {
                    _outboxUpperSequence = await PersistAsync(() => _storage.GetSbbsOutboxUpperSequenceAsync(token)).ConfigureAwait(false);
                    if (_outboxUpperSequence == 0)
                    {
                        await _outboxChanged.WaitAsync(token).ConfigureAwait(false);
                        continue;
                    }
                }

                var page = await PersistAsync(() => _storage.ReadSbbsOutboxPageAsync(_outboxCursor, _outboxUpperSequence, PageSize, token)).ConfigureAwait(false);
                if (page.Count == 0)
                {
                    _outboxCursor = 0;
                    _outboxUpperSequence = 0;
                    continue;
                }
                foreach (var entry in page)
                {
                    token.ThrowIfCancellationRequested();
                    _outboxCursor = entry.Sequence;
                    var mining = await _miner.MineCurrentAsync(entry.Channel, entry.Ciphertext, _options.TimeProvider, token).ConfigureAwait(false);
                    if (mining.Reason == SbbsMiningRefusalReason.Capacity)
                    {
                        await Task.Delay(_options.ReconnectDelay, _options.TimeProvider, token).ConfigureAwait(false);
                        continue;
                    }
                    var wire = mining.Message ?? throw new InvalidOperationException("The SDK did not return a prepared proof.");
                    var previous = entry.Status;
                    entry.TimePosted = wire.TimePosted;
                    entry.Nonce = wire.Nonce.ToArray();
                    // Commit uncertainty before the first possible network write.
                    entry.Status = SbbsOutboxStatus.Indeterminate;
                    if (!await PersistAsync(() => _storage.TryUpdateSbbsOutboxAsync(entry, token)).ConfigureAwait(false))
                    {
                        continue;
                    }

                    entry.AttemptRevision++;
                    SbbsSendAttemptResult? result = null;
                    Exception? attemptFailure = null;
                    try
                    {
                        result = await generation.Session.SendAttemptAsync(wire, token).ConfigureAwait(false);
                    }
                    catch (Exception error)
                    {
                        attemptFailure = error;
                    }
                    // An exception without a returned outcome proves no unwritten
                    // boundary. Preserve uncertainty and finish the final CAS first.
                    entry.Status = result?.Status switch
                    {
                        SbbsSendAttemptStatus.NodeExchangeCompleted => SbbsOutboxStatus.NodeExchangeCompleted,
                        SbbsSendAttemptStatus.NotWritten when previous == SbbsOutboxStatus.QueuedLocally => SbbsOutboxStatus.QueuedLocally,
                        _ => SbbsOutboxStatus.Indeterminate
                    };
                    // Join this transaction even during shutdown. A stale revision
                    // never changes a newer attempt or a completed obligation.
                    try
                    {
                        await _storage.TryUpdateSbbsOutboxAsync(entry, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception error)
                    {
                        if (attemptFailure is not null &&
                            (attemptFailure is not OperationCanceledException canceled || !OwnCancellation(canceled, token)))
                        {
                            throw new PersistenceFailureException(new AggregateException(attemptFailure, error));
                        }

                        throw new PersistenceFailureException(error);
                    }
                    if (attemptFailure is not null)
                    {
                        ExceptionDispatchInfo.Capture(attemptFailure).Throw();
                    }

                    if (result!.Error is not null)
                    {
                        return; // The session publishes the working failure.
                    }

                    switch (result.Reason)
                    {
                        case SbbsSendRefusalReason.Capacity:
                        case SbbsSendRefusalReason.ProofExpired:
                            await Task.Delay(_options.ReconnectDelay, _options.TimeProvider, token).ConfigureAwait(false);
                            continue;
                        case SbbsSendRefusalReason.CallerCanceled:
                            token.ThrowIfCancellationRequested();
                            return;
                        case SbbsSendRefusalReason.OwnerStopped:
                        case SbbsSendRefusalReason.Deadline:
                            return;
                        case SbbsSendRefusalReason.None when result.Status == SbbsSendAttemptStatus.NodeExchangeCompleted:
                            break;
                        default:
                            throw new InvalidOperationException("The SDK returned an incomplete send outcome without a failure or refusal reason.");
                    }
                }
            }
        }
    }
}
