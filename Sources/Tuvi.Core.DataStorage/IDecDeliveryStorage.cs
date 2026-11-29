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

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Tuvi.Core.Entities;

namespace Tuvi.Core.DataStorage
{
    public interface IDecDeliveryStorage
    {
        Task AddIncomingDeliveryAsync(string account, string envelopeHash, DateTimeOffset receivedAtUtc, CancellationToken cancellationToken = default);

        Task<IReadOnlyList<StoredDeliveryReference>> ReadDueDeliveryReferencesAsync(string account, DateTimeOffset now, int limit, CancellationToken cancellationToken = default);

        Task DeferDeliveryAsync(string account, string envelopeHash, DateTimeOffset nextAttemptUtc, CancellationToken cancellationToken = default);

        Task MarkDeliveryImportedAsync(string account, string envelopeHash, CancellationToken cancellationToken = default);

        Task<DecMessage> ImportDecMessageAsync(EmailAddress account, DecMessage message, CancellationToken cancellationToken = default);

        Task BindDeliveryMailboxAsync(string account, string address, CancellationToken cancellationToken = default);

        Task EnqueueSbbsAsync(StoredSbbsOutbox entry, CancellationToken cancellationToken = default);

        Task<IReadOnlyList<StoredSbbsOutbox>> ReadSbbsOutboxAsync(int limit, bool includeCompleted = false, CancellationToken cancellationToken = default);

        Task<long> GetSbbsOutboxUpperSequenceAsync(CancellationToken cancellationToken = default);

        Task<IReadOnlyList<StoredSbbsOutbox>> ReadSbbsOutboxPageAsync(long afterSequence, long upperSequence, int limit, CancellationToken cancellationToken = default);

        Task<bool> TryUpdateSbbsOutboxAsync(StoredSbbsOutbox entry, CancellationToken cancellationToken = default);
    }

    public sealed class StoredDeliveryReference
    {
        public long Sequence { get; set; }
        public string EnvelopeHash { get; set; }
        public DateTimeOffset NextAttemptUtc { get; set; }
    }

    public enum SbbsOutboxStatus
    {
        QueuedLocally = 0,
        NodeExchangeCompleted = 1,
        Indeterminate = 2
    }

    public sealed class StoredSbbsOutbox
    {
        public long Sequence { get; set; }
        public long AttemptRevision { get; set; }
        public ReadOnlyMemory<byte> Id { get; set; }
        public ulong Channel { get; set; }
        public ReadOnlyMemory<byte> Ciphertext { get; set; }
        public ulong TimePosted { get; set; }
        public ReadOnlyMemory<byte> Nonce { get; set; }
        public SbbsOutboxStatus Status { get; set; }
    }

    public sealed class DeliveryMailboxConflictException : InvalidOperationException
    {
        public DeliveryMailboxConflictException()
        {
        }

        public DeliveryMailboxConflictException(string message) : base(message)
        {
        }

        public DeliveryMailboxConflictException(string message, Exception innerException) : base(message, innerException)
        {
        }
    }
}
