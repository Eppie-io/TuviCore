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
using Tuvi.Core.Mail;

namespace Tuvi.Core.Impl
{
    // Admission covers the entire service call, so retiring a mailbox cannot interrupt its later steps.
    internal sealed class OwnedAccountService : IAccountService
    {
        internal sealed class Operation : IDisposable
        {
            private readonly OwnedAccountService _owner;
            private int _released;
            public bool Active = true;

            internal Operation(OwnedAccountService owner)
            {
                _owner = owner;
            }

            internal Task RunAsync(Func<IAccountService, Task> action)
            {
                return _owner.RunAsync(action, this);
            }

            internal bool TryRelease()
            {
                return Interlocked.Exchange(ref _released, 1) == 0;
            }

            public void Dispose()
            {
                _owner.Release(this);
            }
        }

        private readonly object _gate = new object();
        private readonly AsyncLocal<Operation> _executing = new AsyncLocal<Operation>();
        private readonly TaskCompletionSource<bool> _closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Account _settings;
        private readonly string _decentralizedName;
        private IAccountService _service;
        private IMailBox _mailbox;
        private bool _initialized;
        private bool _closing;
        private bool _disposalStarted;
        private int _operations;

        internal Account Account { get; }
        internal int AccountId => _settings.Id;
        internal bool IsExecutingOperation => _executing.Value != null && Volatile.Read(ref _executing.Value.Active);
        internal bool IsPreparing
        {
            get
            {
                lock (_gate)
                {
                    return !_initialized;
                }
            }
        }
        internal bool IsClosing
        {
            get
            {
                lock (_gate)
                {
                    return _closing;
                }
            }
        }

        internal OwnedAccountService(Account account)
        {
            Account = account;
            _settings = CaptureSettings(account, out _decentralizedName);
        }

        internal bool Matches(Account account)
        {
            var settings = CaptureSettings(account, out var decentralizedName);
            return _settings.Id == account.Id && _settings.GroupId == settings.GroupId &&
                string.Equals(_settings.Email?.Name, settings.Email?.Name, StringComparison.Ordinal) &&
                string.Equals(_decentralizedName, decentralizedName, StringComparison.Ordinal) &&
                _settings.DeepEquals(settings);
        }

        internal bool HasSameIncomingSource(Account account)
        {
            return HaveSameIncomingSource(_settings, account);
        }

        internal static bool HaveSameIncomingSource(Account first, Account second)
        {
            return first.Type == second.Type &&
                first.IncomingMailProtocol == second.IncomingMailProtocol &&
                first.IncomingServerPort == second.IncomingServerPort &&
                string.Equals(first.IncomingServerAddress, second.IncomingServerAddress, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(GetIncomingLogin(first), GetIncomingLogin(second), StringComparison.Ordinal) &&
                string.Equals((first.AuthData as ProtonAuthData)?.UserId, (second.AuthData as ProtonAuthData)?.UserId, StringComparison.Ordinal);
        }

        private static string GetIncomingLogin(Account account)
        {
            return account.AuthData is BasicAuthData basic && !string.IsNullOrEmpty(basic.IncomingLogin)
                ? basic.IncomingLogin
                : account.Email?.Address;
        }

        internal void Initialize(IAccountService service, IMailBox mailbox)
        {
            lock (_gate)
            {
                _service = service;
                _mailbox = mailbox;
                _initialized = true;
            }
            TryClose();
        }

        internal void StopAdmission()
        {
            lock (_gate)
            {
                _closing = true;
            }
        }

        internal Task CloseAsync()
        {
            StopAdmission();
            TryClose();
            return _closed.Task;
        }

        internal Operation Admit()
        {
            return Enter();
        }

        private void TryClose()
        {
            IMailBox mailbox;
            lock (_gate)
            {
                if (!_initialized || !_closing || _operations != 0 || _disposalStarted)
                {
                    return;
                }
                _disposalStarted = true;
                mailbox = _mailbox;
                _mailbox = null;
            }
            var previous = _executing.Value;
            var cleanup = new Operation(this);
            _executing.Value = cleanup;
            try
            {
                mailbox?.Dispose();
                _closed.TrySetResult(true);
            }
#pragma warning disable CA1031 // The Core owner observes cleanup failure after every mailbox has received a close attempt.
            catch (Exception ex)
            {
                _closed.TrySetException(ex);
            }
#pragma warning restore CA1031
            finally
            {
                Volatile.Write(ref cleanup.Active, false);
                _executing.Value = previous;
            }
        }

        internal async Task RunAsync(Func<IAccountService, Task> action)
        {
            await RunAsync(action, Enter()).ConfigureAwait(false);
        }

        internal Task RunIfOpenAsync(Func<IAccountService, Task> action)
        {
            var operation = Enter(throwIfClosed: false);
            return operation == null ? Task.CompletedTask : RunAsync(action, operation);
        }

        private async Task RunAsync(Func<IAccountService, Task> action, Operation operation)
        {
            var previous = _executing.Value;
            _executing.Value = operation;
            try
            {
                await action(_service).ConfigureAwait(false);
            }
            finally
            {
                Exit(operation, previous);
            }
        }

        private async Task<T> RunAsync<T>(Func<IAccountService, Task<T>> action)
        {
            var operation = Enter();
            var previous = _executing.Value;
            _executing.Value = operation;
            try
            {
                return await action(_service).ConfigureAwait(false);
            }
            finally
            {
                Exit(operation, previous);
            }
        }

        private Operation Enter(bool throwIfClosed = true)
        {
            lock (_gate)
            {
                if (_closing || !_initialized)
                {
                    if (throwIfClosed)
                    {
                        throw new ObjectDisposedException(nameof(OwnedAccountService));
                    }
                    return null;
                }
                ++_operations;
            }
            return new Operation(this);
        }

        private void Exit(Operation operation, Operation previous)
        {
            _executing.Value = previous;
            Release(operation);
        }

        private void Release(Operation operation)
        {
            if (!operation.TryRelease())
            {
                return;
            }
            Volatile.Write(ref operation.Active, false);
            lock (_gate)
            {
                --_operations;
            }
            TryClose();
        }

        private static Account CaptureSettings(Account source, out string decentralizedName)
        {
            var settings = new Account
            {
                Id = source.Id,
                Email = source.Email,
                GroupId = source.GroupId,
                Type = source.Type,
                DecentralizedAccountIndex = source.DecentralizedAccountIndex,
                AuthData = CopyAuthentication(source.AuthData),
                IncomingServerAddress = source.IncomingServerAddress,
                IncomingServerPort = source.IncomingServerPort,
                IncomingMailProtocol = source.IncomingMailProtocol,
                OutgoingServerAddress = source.OutgoingServerAddress,
                OutgoingServerPort = source.OutgoingServerPort,
                OutgoingMailProtocol = source.OutgoingMailProtocol,
                IsBackupAccountSettingsEnabled = source.IsBackupAccountSettingsEnabled,
                IsBackupAccountMessagesEnabled = source.IsBackupAccountMessagesEnabled,
                SynchronizationInterval = source.SynchronizationInterval,
                MessageFooter = source.MessageFooter,
                IsMessageFooterEnabled = source.IsMessageFooterEnabled,
                ExternalContentPolicy = source.ExternalContentPolicy
            };
            decentralizedName = source.GetDecentralizedName();
            return settings;
        }

        private static IAuthenticationData CopyAuthentication(IAuthenticationData data)
        {
            if (data is BasicAuthData basic)
            {
                return new BasicAuthData
                {
                    Password = basic.Password,
                    IncomingLogin = basic.IncomingLogin,
                    IncomingPassword = basic.IncomingPassword,
                    OutgoingLogin = basic.OutgoingLogin,
                    OutgoingPassword = basic.OutgoingPassword
                };
            }
            if (data is OAuth2Data oauth)
            {
                return new OAuth2Data
                {
                    RefreshToken = oauth.RefreshToken,
                    AuthAssistantId = oauth.AuthAssistantId
                };
            }
            if (data is ProtonAuthData proton)
            {
                return new ProtonAuthData
                {
                    UserId = proton.UserId,
                    RefreshToken = proton.RefreshToken,
                    SaltedPassword = proton.SaltedPassword
                };
            }
            return data;
        }

        public event EventHandler<MessageDeletedEventArgs> MessageDeleted
        {
            add
            {
                _service.MessageDeleted += value;
            }
            remove
            {
                _service.MessageDeleted -= value;
            }
        }

        public event EventHandler<MessagesAttributeChangedEventArgs> MessagesIsReadChanged
        {
            add
            {
                _service.MessagesIsReadChanged += value;
            }
            remove
            {
                _service.MessagesIsReadChanged -= value;
            }
        }

        public event EventHandler<MessagesAttributeChangedEventArgs> MessagesIsFlaggedChanged
        {
            add
            {
                _service.MessagesIsFlaggedChanged += value;
            }
            remove
            {
                _service.MessagesIsFlaggedChanged -= value;
            }
        }

        public event EventHandler<UnreadMessagesReceivedEventArgs> UnreadMessagesReceived
        {
            add
            {
                _service.UnreadMessagesReceived += value;
            }
            remove
            {
                _service.UnreadMessagesReceived -= value;
            }
        }

        public event EventHandler<FolderMessagesReceivedEventArgs> MessagesReceived
        {
            add
            {
                _service.MessagesReceived += value;
            }
            remove
            {
                _service.MessagesReceived -= value;
            }
        }

        public Task SendMessageAsync(Message message, bool encrypt, bool sign, CancellationToken cancellationToken = default)
        {
            return RunAsync(service => service.SendMessageAsync(message, encrypt, sign, cancellationToken));
        }

        public Task MarkMessageAsReadAsync(Message message, CancellationToken cancellationToken = default)
        {
            return RunAsync(service => service.MarkMessageAsReadAsync(message, cancellationToken));
        }

        public Task MarkMessagesAsReadAsync(IEnumerable<Message> messages, CancellationToken cancellationToken = default)
        {
            return RunAsync(service => service.MarkMessagesAsReadAsync(messages, cancellationToken));
        }

        public Task MarkMessageAsUnReadAsync(Message message, CancellationToken cancellationToken = default)
        {
            return RunAsync(service => service.MarkMessageAsUnReadAsync(message, cancellationToken));
        }

        public Task MarkMessagesAsUnReadAsync(IEnumerable<Message> messages, CancellationToken cancellationToken = default)
        {
            return RunAsync(service => service.MarkMessagesAsUnReadAsync(messages, cancellationToken));
        }

        public Task FlagMessageAsync(Message message, CancellationToken cancellationToken = default)
        {
            return RunAsync(service => service.FlagMessageAsync(message, cancellationToken));
        }

        public Task FlagMessagesAsync(IEnumerable<Message> messages, CancellationToken cancellationToken = default)
        {
            return RunAsync(service => service.FlagMessagesAsync(messages, cancellationToken));
        }

        public Task UnflagMessageAsync(Message message, CancellationToken cancellationToken = default)
        {
            return RunAsync(service => service.UnflagMessageAsync(message, cancellationToken));
        }

        public Task UnflagMessagesAsync(IEnumerable<Message> messages, CancellationToken cancellationToken = default)
        {
            return RunAsync(service => service.UnflagMessagesAsync(messages, cancellationToken));
        }

        public Task<Message> GetMessageBodyAsync(Message message, CancellationToken cancellationToken = default)
        {
            return RunAsync(service => service.GetMessageBodyAsync(message, cancellationToken));
        }

        public Task<Message> GetMessageBodyHighPriorityAsync(Message message, CancellationToken cancellationToken = default)
        {
            return RunAsync(service => service.GetMessageBodyHighPriorityAsync(message, cancellationToken));
        }

        public Task<IReadOnlyList<Message>> ReceiveNewMessagesInFolderAsync(Folder folder, CancellationToken cancellationToken = default)
        {
            return RunAsync(service => service.ReceiveNewMessagesInFolderAsync(folder, cancellationToken));
        }

        public Task DeleteMessageAsync(Message message, CancellationToken cancellationToken = default)
        {
            return RunAsync(service => service.DeleteMessageAsync(message, cancellationToken));
        }

        public Task DeleteMessagesAsync(Folder folder, IReadOnlyList<Message> messages, CancellationToken cancellationToken = default)
        {
            return RunAsync(service => service.DeleteMessagesAsync(folder, messages, cancellationToken));
        }

        public Task PermanentDeleteMessageAsync(Message message, CancellationToken cancellationToken = default)
        {
            return RunAsync(service => service.PermanentDeleteMessageAsync(message, cancellationToken));
        }

        public Task<Message> CreateDraftMessageAsync(Message message, CancellationToken cancellationToken = default)
        {
            return RunAsync(service => service.CreateDraftMessageAsync(message, cancellationToken));
        }

        public Task<Message> UpdateDraftMessageAsync(uint id, Message message, CancellationToken cancellationToken = default)
        {
            return RunAsync(service => service.UpdateDraftMessageAsync(id, message, cancellationToken));
        }

        public Task RestoreMessagesAsync(Folder folder, IReadOnlyList<Message> messageList, CancellationToken cancellationToken = default)
        {
            return RunAsync(service => service.RestoreMessagesAsync(folder, messageList, cancellationToken));
        }

        public Task AddMessagesToDataStorageAsync(Folder folder, IReadOnlyList<Message> messageList, CancellationToken cancellationToken)
        {
            return RunAsync(service => service.AddMessagesToDataStorageAsync(folder, messageList, cancellationToken));
        }

        public Task<int> GetUnreadMessagesCountInFolderAsync(Folder folder, CancellationToken cancellationToken = default)
        {
            return RunAsync(service => service.GetUnreadMessagesCountInFolderAsync(folder, cancellationToken));
        }

        public Task<IReadOnlyList<Message>> ReceiveEarlierMessagesAsync(Folder folder, int count, CancellationToken cancellationToken)
        {
            return RunAsync(service => service.ReceiveEarlierMessagesAsync(folder, count, cancellationToken));
        }

        public Task UpdateFolderStructureAsync(CancellationToken cancellationToken)
        {
            return RunAsync(service => service.UpdateFolderStructureAsync(cancellationToken));
        }

        public Task SynchronizeAsync(bool full, CancellationToken cancellationToken)
        {
            return RunAsync(service => service.SynchronizeAsync(full, cancellationToken));
        }

        public Task SynchronizeFolderAsync(Folder folder, bool full, CancellationToken cancellationToken)
        {
            return RunAsync(service => service.SynchronizeFolderAsync(folder, full, cancellationToken));
        }

        public Task MoveMessagesAsync(Folder folder, Folder targetFolder, IReadOnlyList<Message> messages, CancellationToken cancellationToken)
        {
            return RunAsync(service => service.MoveMessagesAsync(folder, targetFolder, messages, cancellationToken));
        }

        public Task<Folder> CreateFolderAsync(string folderName, CancellationToken cancellationToken = default)
        {
            return RunAsync(service => service.CreateFolderAsync(folderName, cancellationToken));
        }

        public Task DeleteFolderAsync(Folder folder, CancellationToken cancellationToken = default)
        {
            return RunAsync(service => service.DeleteFolderAsync(folder, cancellationToken));
        }

        public Task<Folder> RenameFolderAsync(Folder folder, string newName, CancellationToken cancellationToken = default)
        {
            return RunAsync(service => service.RenameFolderAsync(folder, newName, cancellationToken));
        }
    }
}
