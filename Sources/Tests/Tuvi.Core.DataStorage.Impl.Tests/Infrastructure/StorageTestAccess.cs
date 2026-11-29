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
using System.Threading;
using System.Threading.Tasks;
using SQLite;

namespace Tuvi.Core.DataStorage.Tests.Infrastructure
{
    public static class StorageTestAccess
    {
        public static IDataStorage Create(string path)
        {
            return new ControlledStorage(path);
        }

        internal static IDataStorage Create(string path, SemaphoreSlim gate)
        {
            return new ControlledStorage(path, gate);
        }

        internal static IDataStorage Create(string path, Func<SQLiteConnectionString, SQLiteConnectionWithLock> connectionFactory)
        {
            return new ControlledStorage(path, connectionFactory: connectionFactory);
        }

        internal static Impl.PasswordProtectedStorage Lifecycle(IDataStorage storage)
        {
            return (Impl.PasswordProtectedStorage)storage;
        }

        public static Task ExecuteAsync(IDataStorage storage, Action<SQLiteConnection> operation)
        {
            if (storage == null)
            {
                throw new ArgumentNullException(nameof(storage));
            }
            if (operation == null)
            {
                throw new ArgumentNullException(nameof(operation));
            }
            return Lifecycle(storage).ExecuteDatabaseAsync((connection, _) => operation(connection), CancellationToken.None);
        }

        public static Task<T> ReadAsync<T>(IDataStorage storage, Func<SQLiteConnection, T> operation)
        {
            if (storage == null)
            {
                throw new ArgumentNullException(nameof(storage));
            }
            if (operation == null)
            {
                throw new ArgumentNullException(nameof(operation));
            }
            return Lifecycle(storage).ExecuteDatabaseAsync((connection, _) => operation(connection), CancellationToken.None);
        }

        public static async Task SeedProtonAsync(IDataStorage storage, int accountId, string subject)
        {
            if (storage == null)
            {
                throw new ArgumentNullException(nameof(storage));
            }
            var proton = (Tuvi.Proton.IStorage)storage;
            await proton.AddMessageIDs(accountId, new[] { "shared-message" }).ConfigureAwait(false);
            await proton.AddOrUpdateMessagesAsync(accountId, new[]
            {
                new Tuvi.Proton.Message {
MessageId = "shared-message",
Subject = subject,
LabelIds = new[] { "shared-label" }
}
            }).ConfigureAwait(false);
        }

        public static Task<int[]> ProtonCountsAsync(IDataStorage storage, int accountId)
        {
            return ReadAsync(storage, connection => new[]
            {
                connection.ExecuteScalar<int>("SELECT COUNT(*) FROM ProtonMessageLabelV2 WHERE AccountId = ?", accountId),
                connection.ExecuteScalar<int>("SELECT COUNT(*) FROM ProtonMessage WHERE AccountId = ?", accountId),
                connection.ExecuteScalar<int>("SELECT COUNT(*) FROM ProtonMessageIdV3 WHERE AccountId = ?", accountId),
                connection.ExecuteScalar<int>("SELECT COUNT(*) FROM ProtonLabelV3 WHERE AccountId = ?", accountId)
            });
        }

        private sealed class ControlledStorage : Impl.DataStorage
        {
            private readonly Func<SQLiteConnectionString, SQLiteConnectionWithLock> _connectionFactory;

            internal ControlledStorage(string path, SemaphoreSlim gate = null,
                Func<SQLiteConnectionString, SQLiteConnectionWithLock> connectionFactory = null) : base(path, gate)
            {
                _connectionFactory = connectionFactory;
            }

            protected override Impl.StorageConnection CreateConnection(SQLiteConnectionString options)
            {
                return _connectionFactory == null ? base.CreateConnection(options) : new Impl.StorageConnection(_connectionFactory(options));
            }
        }
    }
}
