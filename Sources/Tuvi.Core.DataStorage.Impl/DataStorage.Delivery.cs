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
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SQLite;
using Tuvi.Core.Entities;

namespace Tuvi.Core.DataStorage.Impl
{
    internal sealed class DeliveryReferenceRow
    {
        [PrimaryKey, AutoIncrement]
        public long Id { get; set; }
        public string Account { get; set; }
        public string EnvelopeHash { get; set; }
        public DateTime NextAttemptUtc { get; set; }
        public bool Imported { get; set; }
    }
    internal sealed class DeliveryMailboxRow
    {
        [PrimaryKey]
        public string Account { get; set; }
        [Indexed(Unique = true)]
        public string Address { get; set; }
    }
    internal sealed class DeliveryOutboxRow
    {
        [PrimaryKey, AutoIncrement]
        public long Id { get; set; }
        [Indexed(Unique = true)]
        public byte[] MessageId { get; set; }
        public long AttemptRevision { get; set; }
        public long Channel { get; set; }
        public byte[] Ciphertext { get; set; }
        public long TimePosted { get; set; }
        public byte[] Nonce { get; set; }
        public int Status { get; set; }
    }

    internal partial class DataStorage
    {
        private static void DeleteDeliveryAccount(SQLiteConnection connection, string account)
        {
            connection.Execute("DELETE FROM DeliveryReferenceRow WHERE Account = ?", account);
            connection.Execute("DELETE FROM DeliveryMailboxRow WHERE Account = ?", account);
            // Accepted ciphertext is Core-owned and survives source-account deletion.
        }

        public Task AddIncomingDeliveryAsync(string account, string envelopeHash, DateTimeOffset receivedAtUtc, CancellationToken cancellationToken = default)
        {
            ValidateReference(account, envelopeHash);
            return ExecuteDatabaseAsync((connection, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                connection.Execute("INSERT OR IGNORE INTO DeliveryReferenceRow(Account, EnvelopeHash, NextAttemptUtc, Imported) VALUES (?, ?, ?, 0)", account, envelopeHash, receivedAtUtc.UtcDateTime);
            }, cancellationToken);
        }

        public Task<IReadOnlyList<StoredDeliveryReference>> ReadDueDeliveryReferencesAsync(string account, DateTimeOffset now, int limit, CancellationToken cancellationToken = default)
        {
            if (limit <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(limit));
            }

            return ExecuteDatabaseAsync<IReadOnlyList<StoredDeliveryReference>>((connection, ct) => connection.Table<DeliveryReferenceRow>()
                            .Where(row => row.Account == account && !row.Imported && row.NextAttemptUtc <= now.UtcDateTime)
                            .OrderBy(row => row.NextAttemptUtc).ThenBy(row => row.Id).Take(limit).ToList(ct)
                            .Select(row => new StoredDeliveryReference { Sequence = row.Id, EnvelopeHash = row.EnvelopeHash, NextAttemptUtc = new DateTimeOffset(DateTime.SpecifyKind(row.NextAttemptUtc, DateTimeKind.Utc)) }).ToArray(), cancellationToken);
        }

        public Task DeferDeliveryAsync(string account, string envelopeHash, DateTimeOffset nextAttemptUtc, CancellationToken cancellationToken = default)
        {
            ValidateReference(account, envelopeHash);
            return ExecuteDatabaseAsync((connection, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                connection.Execute("UPDATE DeliveryReferenceRow SET NextAttemptUtc = ? WHERE Account = ? AND EnvelopeHash = ? AND Imported = 0", nextAttemptUtc.UtcDateTime, account, envelopeHash);
            }, cancellationToken);
        }

        public Task MarkDeliveryImportedAsync(string account, string envelopeHash, CancellationToken cancellationToken = default)
        {
            ValidateReference(account, envelopeHash);
            return ExecuteDatabaseAsync((connection, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                connection.Execute("UPDATE DeliveryReferenceRow SET Imported = 1 WHERE Account = ? AND EnvelopeHash = ?", account, envelopeHash);
            }, cancellationToken);
        }

        public Task<DecMessage> ImportDecMessageAsync(EmailAddress account, DecMessage message, CancellationToken cancellationToken = default)
        {
            if (account is null)
            {
                throw new ArgumentNullException(nameof(account));
            }

            if (message is null)
            {
                throw new ArgumentNullException(nameof(message));
            }

            string key = account.Address.ToUpperInvariant();
            ValidateReference(key, message.Hash);
            return ExecuteDatabaseAsync((connection, ct) =>
            {
                connection.RunInTransaction(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    var reference = connection.Find<DeliveryReferenceRow>(row => row.Account == key && row.EnvelopeHash == message.Hash);
                    if (reference is null)
                    {
                        throw new InvalidOperationException("The delivery reference must be persisted before import.");
                    }

                    if (reference.Imported)
                    {
                        return;
                    }

                    message.Path = CreatePath(account, message.FolderName);
                    var existing = connection.Find<DecMessage>(row => row.Path == message.Path && row.Hash == message.Hash);
                    if (existing is null)
                    {
                        connection.Insert(message);
                        message.Id = (uint)GetLastRowId(connection);
                    }
                    else
                    {
                        message.Id = existing.Id;
                    }

                    reference.Imported = true;
                    connection.Update(reference);
                    ct.ThrowIfCancellationRequested();
                });
                return message;
            }, cancellationToken);
        }

        public Task BindDeliveryMailboxAsync(string account, string address, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(account))
            {
                throw new ArgumentException("An account is required.", nameof(account));
            }

            if (string.IsNullOrWhiteSpace(address))
            {
                throw new ArgumentException("An address is required.", nameof(address));
            }

            return ExecuteDatabaseAsync((connection, ct) => connection.RunInTransaction(() =>
                        {
                            ct.ThrowIfCancellationRequested();
                            var owner = connection.Find<DeliveryMailboxRow>(row => row.Address == address);
                            if (owner != null && owner.Account != account)
                            {
                                throw new DeliveryMailboxConflictException("The SBBS address already belongs to another account.");
                            }

                            connection.InsertOrReplace(new DeliveryMailboxRow { Account = account, Address = address });
                        }), cancellationToken);
        }

        public Task EnqueueSbbsAsync(StoredSbbsOutbox entry, CancellationToken cancellationToken = default)
        {
            if (entry is null)
            {
                throw new ArgumentNullException(nameof(entry));
            }

            var row = ToOutbox(entry);
            return ExecuteDatabaseAsync((connection, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                connection.Insert(row, "OR IGNORE");
            }, cancellationToken);
        }

        public Task<IReadOnlyList<StoredSbbsOutbox>> ReadSbbsOutboxAsync(int limit, bool includeCompleted = false, CancellationToken cancellationToken = default)
        {
            if (limit <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(limit));
            }

            return ExecuteDatabaseAsync<IReadOnlyList<StoredSbbsOutbox>>((connection, ct) =>
            {
                var query = connection.Table<DeliveryOutboxRow>();
                if (!includeCompleted)
                {
                    query = query.Where(row => row.Status != (int)SbbsOutboxStatus.NodeExchangeCompleted);
                }

                return query.OrderBy(row => row.Id).Take(limit).ToList(ct).Select(FromOutbox).ToArray();
            }, cancellationToken);
        }

        public Task<long> GetSbbsOutboxUpperSequenceAsync(CancellationToken cancellationToken = default) => ExecuteDatabaseAsync((connection, ct) => connection.ExecuteScalar<long>($"SELECT COALESCE(MAX(Id), 0) FROM DeliveryOutboxRow WHERE Status <> {(int)SbbsOutboxStatus.NodeExchangeCompleted}"), cancellationToken);

        public Task<IReadOnlyList<StoredSbbsOutbox>> ReadSbbsOutboxPageAsync(long afterSequence, long upperSequence, int limit, CancellationToken cancellationToken = default)
        {
            if (limit <= 0 || afterSequence < 0 || upperSequence < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(limit));
            }

            return ExecuteDatabaseAsync<IReadOnlyList<StoredSbbsOutbox>>((connection, ct) => connection.Table<DeliveryOutboxRow>()
                            .Where(row => row.Id > afterSequence && row.Id <= upperSequence && row.Status != (int)SbbsOutboxStatus.NodeExchangeCompleted).OrderBy(row => row.Id).Take(limit).ToList(ct).Select(FromOutbox).ToArray(), cancellationToken);
        }

        public Task<bool> TryUpdateSbbsOutboxAsync(StoredSbbsOutbox entry, CancellationToken cancellationToken = default)
        {
            if (entry is null)
            {
                throw new ArgumentNullException(nameof(entry));
            }

            var row = ToOutbox(entry);
            return ExecuteDatabaseAsync((connection, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                return connection.Execute($"UPDATE DeliveryOutboxRow SET TimePosted = ?, Nonce = ?, Status = ?, AttemptRevision = AttemptRevision + 1 WHERE Id = ? AND MessageId = ? AND AttemptRevision = ? AND Status <> {(int)SbbsOutboxStatus.NodeExchangeCompleted}", row.TimePosted, row.Nonce, row.Status, entry.Sequence, row.MessageId, entry.AttemptRevision) == 1;
            }, cancellationToken);
        }

        private static void ValidateOutbox(StoredSbbsOutbox entry)
        {
            if (entry.Id.Length != 32 || entry.Ciphertext.IsEmpty ||
                (entry.Nonce.Length != 4 && !(entry.Nonce.IsEmpty && entry.Status == SbbsOutboxStatus.QueuedLocally)) ||
                (int)entry.Status < 0 || (int)entry.Status > 2)
            {
                throw new ArgumentException("Invalid outgoing SBBS job.", nameof(entry));
            }
        }

        private static DeliveryOutboxRow ToOutbox(StoredSbbsOutbox entry)
        {
            ValidateOutbox(entry);
            return new DeliveryOutboxRow
            {
                MessageId = entry.Id.ToArray(),
                Channel = unchecked((long)entry.Channel),
                Ciphertext = entry.Ciphertext.ToArray(),
                TimePosted = unchecked((long)entry.TimePosted),
                Nonce = entry.Nonce.ToArray(),
                Status = (int)entry.Status,
                AttemptRevision = entry.AttemptRevision
            };
        }

        private static StoredSbbsOutbox FromOutbox(DeliveryOutboxRow row)
        {
            if (row.MessageId is null || row.MessageId.Length != 32)
            {
                throw new InvalidOperationException("Invalid persisted SBBS job identifier.");
            }

            var entry = new StoredSbbsOutbox
            {
                Sequence = row.Id,
                AttemptRevision = row.AttemptRevision,
                Id = row.MessageId,
                Channel = unchecked((ulong)row.Channel),
                Ciphertext = row.Ciphertext,
                TimePosted = unchecked((ulong)row.TimePosted),
                Nonce = row.Nonce,
                Status = (SbbsOutboxStatus)row.Status
            };
            ValidateOutbox(entry);
            return entry;
        }

        private static void ValidateReference(string account, string hash)
        {
            if (string.IsNullOrWhiteSpace(account))
            {
                throw new ArgumentException("An account is required.", nameof(account));
            }

            if (!DecDeliveryReferenceValidation.IsValidEnvelopeHash(hash))
            {
                throw new ArgumentException("Invalid envelope reference.", nameof(hash));
            }
        }
    }
}
