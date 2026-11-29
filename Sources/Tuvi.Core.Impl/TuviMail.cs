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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Tuvi.Core.DataStorage;
using Tuvi.Core.Dec;
using Tuvi.Core.Dec.Names;
using Tuvi.Core.Entities;
using Tuvi.Core.Logging;
using Tuvi.Core.Mail;
using Tuvi.Core.Utils;
using Tuvi.Core.Web.BackupService;
using Tuvi.Core.Web.BackupService.Client;

namespace Tuvi.Core.Impl
{


    public sealed partial class TuviMail : ITuviMail, IDisposable
    {
        private volatile bool _isDisposed;
        private readonly object _lifecycleLock = new object();
        private readonly HashSet<SchedulerWithTimer> _ownedSchedulers = new HashSet<SchedulerWithTimer>();
        private readonly Dictionary<SchedulerWithTimer, SchedulerStop> _schedulerStops = new Dictionary<SchedulerWithTimer, SchedulerStop>();
        private readonly Dictionary<EmailAddress, AccountDeletion> _accountDeletions = new Dictionary<EmailAddress, AccountDeletion>();
        private readonly Dictionary<EmailAddress, TaskCompletionSource<bool>> _accountAdditions = new Dictionary<EmailAddress, TaskCompletionSource<bool>>();
        private readonly AsyncLocal<TaskCompletionSource<bool>[]> _executingAccountAdditions = new AsyncLocal<TaskCompletionSource<bool>[]>();
        private readonly AsyncLocal<AccountDeletion> _executingAccountDeletion = new AsyncLocal<AccountDeletion>();
        private readonly Dictionary<int, AccountUpdate> _accountUpdates = new Dictionary<int, AccountUpdate>();
        private readonly AsyncLocal<AccountUpdate> _executingAccountUpdate = new AsyncLocal<AccountUpdate>();
        private readonly AsyncLocal<OwnedAccountService> _preparingAccountService = new AsyncLocal<OwnedAccountService>();
        private readonly HashSet<OwnedAccountService> _ownedAccountServices = new HashSet<OwnedAccountService>();
        private readonly List<Exception> _serviceCleanupFailures = new List<Exception>();
        private long _accountMembershipVersion;
        private readonly Func<Func<CancellationToken, Task>, double, SchedulerWithTimer> _schedulerFactory;
        private Task _disposeCompletion;
        private Task _applicationResetCompletion;
        private int _contactNotificationsStopped;
        private readonly IMailBoxFactory MailBoxFactory;
        private readonly IMailServerTester MailServerTester;
        private readonly IDataStorage DataStorage;
        private readonly ISecurityManager SecurityManager;
        private readonly IBackupManager BackupManager;
        private readonly IDecStorageClient DecStorageClient;
        private readonly ICredentialsManager _credentialsManager;
        public ICredentialsManager CredentialsManager
        {
            get
            {
                CheckDisposed();
                return _credentialsManager;
            }
        }

        private sealed class SchedulerStop
        {
            public readonly SchedulerWithTimer Scheduler;
            public readonly EmailAddress Email;
            public readonly Task Action;
            public readonly TaskCompletionSource<Exception> Completion = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
            public int Started;

            public SchedulerStop(SchedulerWithTimer scheduler, EmailAddress email)
            {
                Scheduler = scheduler;
                Email = email;
                Action = scheduler.PrepareStop();
            }
        }

        private sealed class AccountDeletion
        {
            public readonly Account Account;
            public readonly EmailAddress Email;
            public readonly int AccountId;
            public readonly OwnedAccountService[] Services;
            public readonly TaskCompletionSource<bool> Completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            public bool NeedsScheduler;

            public AccountDeletion(Account account, OwnedAccountService[] services)
            {
                Account = account;
                Services = services;
                Email = account.Email;
                AccountId = account.Id;
            }
        }

        private sealed class ServicePreparation
        {
            public readonly OwnedAccountService Service;
            public readonly bool Created;
            public bool Retained;

            public ServicePreparation(OwnedAccountService service, bool created)
            {
                Service = service;
                Created = created;
            }
        }

        private sealed class AccountUpdate
        {
            public readonly int AccountId;
            public readonly EmailAddress Email;
            public readonly bool ChangesSource;
            public readonly OwnedAccountService[] Services;
            public readonly Task Check;
            public readonly TaskCompletionSource<bool> Completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            public AccountUpdate(Account account, bool changesSource, OwnedAccountService[] services, Task check)
            {
                AccountId = account.Id;
                Email = account.Email;
                ChangesSource = changesSource;
                Services = services;
                Check = check;
            }
        }

        private sealed class AccountScheduler
        {
            public readonly int AccountId;
            public readonly SchedulerWithTimer Scheduler;

            public AccountScheduler(int accountId, SchedulerWithTimer scheduler)
            {
                AccountId = accountId;
                Scheduler = scheduler;
            }
        }

        private ConcurrentDictionary<EmailAddress, OwnedAccountService> AccountServiceCache = new ConcurrentDictionary<EmailAddress, OwnedAccountService>();
        private ConcurrentDictionary<EmailAddress, AccountScheduler> AccountSchedulers = new ConcurrentDictionary<EmailAddress, AccountScheduler>();

        public event EventHandler<MessagesReceivedEventArgs> MessagesReceived;
        public event EventHandler<UnreadMessagesReceivedEventArgs> UnreadMessagesReceived;
        public event EventHandler<MessageDeletedEventArgs> MessageDeleted;
        public event EventHandler<MessagesAttributeChangedEventArgs> MessagesIsReadChanged;
        public event EventHandler<MessagesAttributeChangedEventArgs> MessagesIsFlaggedChanged;
        public event EventHandler<AccountEventArgs> AccountAdded;
        public event EventHandler<AccountEventArgs> AccountUpdated;
        public event EventHandler<AccountEventArgs> AccountDeleted;
        public event EventHandler<FolderCreatedEventArgs> FolderCreated;
        public event EventHandler<FolderDeletedEventArgs> FolderDeleted;
        public event EventHandler<FolderRenamedEventArgs> FolderRenamed;
        public event EventHandler<ExceptionEventArgs> ExceptionOccurred;
        public event EventHandler<ContactAddedEventArgs> ContactAdded;
        public event EventHandler<ContactChangedEventArgs> ContactChanged;
        public event EventHandler<ContactDeletedEventArgs> ContactDeleted;

        public TuviMail(
            IMailBoxFactory mailBoxFactory,
            IMailServerTester mailServerTester,
            IDataStorage dataStorage,
            ISecurityManager securityManager,
            IBackupManager backupManager,
            ICredentialsManager credentialsManager,
            ImplementationDetailsProvider implementationDetailsProvider,
            IDecStorageClient decStorageClient)
            : this(mailBoxFactory, mailServerTester, dataStorage, securityManager, backupManager, credentialsManager,
                  implementationDetailsProvider, decStorageClient, (IDecDeliveryTransportFactory)null)
        {
        }

        internal TuviMail(
            IMailBoxFactory mailBoxFactory,
            IMailServerTester mailServerTester,
            IDataStorage dataStorage,
            ISecurityManager securityManager,
            IBackupManager backupManager,
            ICredentialsManager credentialsManager,
            ImplementationDetailsProvider implementationDetailsProvider,
            IDecStorageClient decStorageClient,
            IDecDeliveryTransportFactory deliveryTransportFactory)
            : this(mailBoxFactory, mailServerTester, dataStorage, securityManager, backupManager, credentialsManager,
                  implementationDetailsProvider, decStorageClient, (action, interval) => new SchedulerWithTimer(action, interval), deliveryTransportFactory)
        {
        }

        internal TuviMail(
            IMailBoxFactory mailBoxFactory,
            IMailServerTester mailServerTester,
            IDataStorage dataStorage,
            ISecurityManager securityManager,
            IBackupManager backupManager,
            ICredentialsManager credentialsManager,
            ImplementationDetailsProvider implementationDetailsProvider,
            IDecStorageClient decStorageClient,
            Func<Func<CancellationToken, Task>, double, SchedulerWithTimer> schedulerFactory,
            IDecDeliveryTransportFactory deliveryTransportFactory = null)
        {
            if (mailBoxFactory is null)
            {
                throw new ArgumentNullException(nameof(mailBoxFactory));
            }
            if (mailServerTester is null)
            {
                throw new ArgumentNullException(nameof(mailServerTester));
            }
            if (dataStorage is null)
            {
                throw new ArgumentNullException(nameof(dataStorage));
            }
            if (securityManager is null)
            {
                throw new ArgumentNullException(nameof(securityManager));
            }
            if (backupManager is null)
            {
                throw new ArgumentNullException(nameof(backupManager));
            }
            if (credentialsManager is null)
            {
                throw new ArgumentNullException(nameof(credentialsManager));
            }
            if (implementationDetailsProvider is null)
            {
                throw new ArgumentNullException(nameof(implementationDetailsProvider));
            }
            if (decStorageClient is null)
            {
                throw new ArgumentNullException(nameof(decStorageClient));
            }

#if NET461_OR_GREATER || NETSTANDARD || NET5_0_OR_GREATER
            // Note: The CodePagesEncodingProvider was introduced in .NET Framework v4.6.1
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
#endif

            MailBoxFactory = mailBoxFactory;
            MailServerTester = mailServerTester;
            DataStorage = dataStorage;
            SecurityManager = securityManager;
            BackupManager = backupManager;
            _credentialsManager = credentialsManager;
            DecStorageClient = decStorageClient;
            DeliveryTransportFactory = deliveryTransportFactory;
            _schedulerFactory = schedulerFactory ?? throw new ArgumentNullException(nameof(schedulerFactory));

            BackupManager.AccountRestoredAsync += RestoreAccountFromBackupAsync;
            BackupManager.MessagesRestoredAsync += RestoreMessagesFromBackupAsync;

            BackupManager.SetBackupDetails(implementationDetailsProvider);
            SecurityManager.SetKeyDerivationDetails(implementationDetailsProvider);

            DataStorage.ContactAdded += OnStorageContactAdded;
            DataStorage.ContactChanged += OnStorageContactChanged;
        }

        private void OnStorageContactAdded(object sender, ContactAddedEventArgs args)
        {
            RaiseContactNotification(ContactAdded, sender, args);
        }

        private void OnStorageContactChanged(object sender, ContactChangedEventArgs args)
        {
            RaiseContactNotification(ContactChanged, sender, args);
        }

        private void StopContactNotifications()
        {
            if (Interlocked.Exchange(ref _contactNotificationsStopped, 1) == 0)
            {
                DataStorage.ContactAdded -= OnStorageContactAdded;
                DataStorage.ContactChanged -= OnStorageContactChanged;
            }
        }

        private void RaiseContactNotification<TEventArgs>(EventHandler<TEventArgs> handlers, object sender, TEventArgs args)
            where TEventArgs : EventArgs
        {
            if (handlers == null || _isDisposed)
            {
                return;
            }
            foreach (EventHandler<TEventArgs> handler in handlers.GetInvocationList())
            {
                if (_isDisposed)
                {
                    return;
                }
                // Admission occurs at this check. A callback admitted before reset
                // or disposal may still run later; external handlers hold no lock.
                handler(sender, args);
            }
        }

        public ISecurityManager GetSecurityManager()
        {
            CheckDisposed();
            return SecurityManager;
        }

        public IBackupManager GetBackupManager()
        {
            CheckDisposed();
            return BackupManager;
        }

        public ITextUtils GetTextUtils()
        {
            return new TextUtils();
        }

        public async Task TestMailServerAsync(string serverAddress, int serverPort, MailProtocol protocol, ICredentialsProvider credentialsProvider, CancellationToken cancellationToken)
        {
            await MailServerTester.TestAsync(serverAddress,
                                             serverPort,
                                             protocol,
                                             credentialsProvider,
                                             cancellationToken).ConfigureAwait(false);
        }

        public async Task<bool> InitializeApplicationAsync(string password, CancellationToken cancellationToken)
        {
            lock (_lifecycleLock)
            {
                CheckLifecycleReentryLocked();
                CheckDisposed();
            }
            await WaitForIncomingSourceChangesAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await SecurityManager.StartAsync(password, cancellationToken).ConfigureAwait(false);
            }
            catch (DataBasePasswordException)
            {
                CheckDisposed();
                return false;
            }
            CheckDisposed();
            await (DeliveryTransportFactory?.StartAsync(cancellationToken) ?? Task.CompletedTask).ConfigureAwait(false);
            await InitializeAndStartAllAccountSchedulersAsync(cancellationToken).ConfigureAwait(false);
            CheckDisposed();
            return true;
        }

        private async Task InitializeAndStartAllAccountSchedulersAsync(CancellationToken cancellationToken)
        {
            await CancelAccountSchedulersAsync().ConfigureAwait(false);
            while (true)
            {
                await WaitForIncomingSourceChangesAsync(cancellationToken).ConfigureAwait(false);
                long version;
                lock (_lifecycleLock)
                {
                    CheckDisposed();
                    version = _accountMembershipVersion;
                }
                List<Account> accounts;
                try
                {
                    accounts = await GetAccountsAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    CheckDisposed();
                    return;
                }
                catch (DataBaseResetException)
                {
                    throw;
                }
                catch (ObjectDisposedException)
                {
                    throw;
                }
#pragma warning disable CA1031 // Preserve diagnostics for account loading failures.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    this.Log().LogError(ex, "An error occurred while initializing and starting all account scheduler");
                    return;
                }
                lock (_lifecycleLock)
                {
                    CheckDisposed();
                    if (version != _accountMembershipVersion)
                    {
                        continue;
                    }
                    foreach (var account in accounts)
                    {
                        if (_accountDeletions.TryGetValue(account.Email, out var deletion))
                        {
                            if (deletion.AccountId == account.Id)
                            {
                                deletion.NeedsScheduler = true;
                            }
                        }
                        else if (!_accountAdditions.ContainsKey(account.Email) && !AccountSchedulers.ContainsKey(account.Email))
                        {
                            AddAndStartAccountScheduler(account);
                        }
                    }
                    return;
                }
            }
        }

        internal int OwnedSchedulerCount
        {
            get
            {
                lock (_lifecycleLock)
                {
                    return _ownedSchedulers.Count;
                }
            }
        }

        internal SchedulerWithTimer GetAccountScheduler(EmailAddress email)
        {
            lock (_lifecycleLock)
            {
                return AccountSchedulers[email].Scheduler;
            }
        }

        private void AddAndStartAccountScheduler(Account account, AccountDeletion restoring = null)
        {
            lock (_lifecycleLock)
            {
                CheckDisposed();
                CheckSchedulerRegistrationLocked(account.Email, restoring);
                if (AccountSchedulers.ContainsKey(account.Email))
                {
                    return;
                }
                var email = account.Email;
                AccountScheduler registration = null;
                var scheduler = _schedulerFactory(
                    token => CheckForNewMessagesAsync(email, registration, token),
                    TimeSpan.FromMinutes(account.SynchronizationInterval).TotalMilliseconds);
                registration = new AccountScheduler(account.Id, scheduler);
                scheduler.ExceptionOccurred += OnSchedulerExceptionOccurred;
                _ownedSchedulers.Add(scheduler);
                AccountSchedulers[email] = registration;
                scheduler.Start();
            }
        }

        private SchedulerStop RegisterSchedulerStopLocked(SchedulerWithTimer scheduler, EmailAddress email)
        {
            if (!_schedulerStops.TryGetValue(scheduler, out var stop))
            {
                stop = new SchedulerStop(scheduler, email);
                _schedulerStops.Add(scheduler, stop);
            }
            return stop;
        }

        private SchedulerStop[] PrepareAllSchedulerStopsLocked()
        {
            foreach (var entry in AccountSchedulers)
            {
                RegisterSchedulerStopLocked(entry.Value.Scheduler, entry.Key);
            }
            AccountSchedulers.Clear();
            return _schedulerStops.Values.ToArray();
        }

        private Task CancelAccountSchedulersAsync()
        {
            SchedulerStop[] stops;
            lock (_lifecycleLock)
            {
                CheckDisposed();
                stops = PrepareAllSchedulerStopsLocked();
            }
            return StopSchedulersAsync(stops);
        }

        private void StartSchedulerStops(IEnumerable<SchedulerStop> stops)
        {
            foreach (var stop in stops)
            {
                if (Interlocked.CompareExchange(ref stop.Started, 1, 0) == 0)
                {
                    _ = CompleteSchedulerStopAsync(stop);
                }
            }
        }

        private async Task CompleteSchedulerStopAsync(SchedulerStop stop)
        {
            var failures = new List<Exception>();
            TryCleanup(stop.Scheduler.Cancel, failures);
            try
            {
                await stop.Action.ConfigureAwait(false);
            }
#pragma warning disable CA1031 // Release the scheduler after cancellation and its action have both finished.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                if (stop.Action.Exception != null)
                {
                    failures.AddRange(stop.Action.Exception.InnerExceptions);
                }
                else
                {
                    failures.Add(ex);
                }
            }
            stop.Scheduler.ExceptionOccurred -= OnSchedulerExceptionOccurred;
            TryCleanup(() =>
            {
                stop.Scheduler.Dispose();
                lock (_lifecycleLock)
                {
                    _ownedSchedulers.Remove(stop.Scheduler);
                    _schedulerStops.Remove(stop.Scheduler);
                }
            }, failures);
            var failure = GetFailure(failures);
            stop.Completion.TrySetResult(failure);
            if (failure != null)
            {
                this.Log().LogError(failure, "An error occurred while stopping an account scheduler");
            }
        }

        private Task StopSchedulersAsync(SchedulerStop[] stops)
        {
            StartSchedulerStops(stops);
            return WaitForSchedulerStopsAsync(stops);
        }

        private static async Task WaitForSchedulerStopsAsync(IEnumerable<SchedulerStop> stops)
        {
            var failures = await Task.WhenAll(stops.Select(x => x.Completion.Task)).ConfigureAwait(false);
            ThrowFailures(failures.Where(x => x != null).ToList());
        }

        private void CheckLifecycleReentryLocked()
        {
            var update = _executingAccountUpdate.Value;
            bool updating = update != null && _accountUpdates.TryGetValue(update.AccountId, out var active) && ReferenceEquals(update, active);
            var preparing = _preparingAccountService.Value;
            if (updating || (preparing != null && preparing.IsPreparing) ||
                _ownedSchedulers.Any(x => x.IsExecutingAction || x.IsExecutingCancellation) || _ownedAccountServices.Any(x => x.IsExecutingOperation))
            {
                throw new InvalidOperationException("An active check, service operation or cancellation callback must return before waiting for initialization, account deletion, a source change, reset or disposal.");
            }
        }

        private static Exception GetFailure(List<Exception> failures)
        {
            return failures.Count == 0 ? null : failures.Count == 1 ? failures[0] : new AggregateException(failures);
        }

        private static void ThrowFailures(List<Exception> failures)
        {
            var failure = GetFailure(failures);
            if (failure != null)
            {
                ExceptionDispatchInfo.Capture(failure).Throw();
            }
        }

        private void OnSchedulerExceptionOccurred(object sender, ExceptionEventArgs args)
        {
            ExceptionOccurred?.Invoke(this, args);
        }

        private async Task CheckForNewMessagesForceAsync(EmailAddress email, int accountId, CancellationToken cancellationToken)
        {
            SchedulerWithTimer scheduler;
            while (true)
            {
                Task change;
                lock (_lifecycleLock)
                {
                    CheckDisposed();
                    change = GetIncomingSourceChangeLocked(email, accountId);
                    if (change == null)
                    {
                        if (!AccountSchedulers.TryGetValue(email, out var registration))
                        {
                            return;
                        }
                        if (registration.AccountId != accountId)
                        {
                            throw new AccountIsNotExistInDatabaseException();
                        }
                        scheduler = registration.Scheduler;
                        break;
                    }
                }
                await WaitForCompletionAsync(change, cancellationToken).ConfigureAwait(false);
            }
            if (scheduler != null)
            {
                await scheduler.ExecuteActionForceAsync().ConfigureAwait(false);
            }
        }

        private void CheckDisposed()
        {
            if (_isDisposed)
            {
                throw new ObjectDisposedException(nameof(TuviMail));
            }
        }

        private bool IsCurrentAccountSchedulerLocked(EmailAddress email, AccountScheduler registration)
        {
            // A source change can be waiting for this check, so the check must yield instead of joining it.
            return !_isDisposed && registration != null && !_accountDeletions.ContainsKey(email) &&
                AccountSchedulers.TryGetValue(email, out var current) && ReferenceEquals(current, registration) &&
                (!_accountUpdates.TryGetValue(registration.AccountId, out var update) || !update.ChangesSource);
        }

        private async Task CheckForNewMessagesAsync(EmailAddress email, AccountScheduler registration, CancellationToken cancellationToken)
        {
            if (_isDisposed)
            {
                return;
            }
            var owned = (OwnedAccountService)await GetAccountServiceAsync(email, registration.AccountId, cancellationToken, checking: registration).ConfigureAwait(false);
            if (owned == null)
            {
                return;
            }
            await owned.RunIfOpenAsync(async accountService =>
            {
                var current = owned.Account;
                await accountService.UpdateFolderStructureAsync(cancellationToken).ConfigureAwait(false);
                foreach (var folder in current.FoldersStructure)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (_isDisposed)
                    {
                        return;
                    }
                    await LoadNewMessagesAsync(folder, accountService, cancellationToken).ConfigureAwait(false);
                }
                if (!cancellationToken.IsCancellationRequested && !_isDisposed)
                {
                    await accountService.SynchronizeAsync(full: false, cancellationToken).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
        }

        public Task ResetApplicationAsync()
        {
            TaskCompletionSource<bool> completion;
            SchedulerStop[] stops;
            Task[] operations;
            lock (_lifecycleLock)
            {
                CheckShutdownReentryLocked();
                if (_applicationResetCompletion != null)
                {
                    return _applicationResetCompletion;
                }
                CheckDisposed();
                _isDisposed = true;
                completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _applicationResetCompletion = completion.Task;
                stops = PrepareAllSchedulerStopsLocked();
                operations = GetAcceptedAccountOperationsLocked();
            }
            // Shutdown must make progress even if an external caller blocks its UI context in Dispose.
            _ = Task.Run(() => CompleteApplicationResetAsync(stops, operations, completion));
            return completion.Task;
        }

        private async Task CompleteApplicationResetAsync(SchedulerStop[] stops, Task[] operations, TaskCompletionSource<bool> completion)
        {
            try
            {
                var failures = new List<Exception>();
                TryCleanup(StopContactNotifications, failures);
                await CompleteAccountWorkAsync(stops, operations, failures).ConfigureAwait(false);
                ThrowFailures(failures);
                await SecurityManager.ResetAsync().ConfigureAwait(false);
                completion.TrySetResult(true);
            }
#pragma warning disable CA1031 // Every caller observes the same terminal reset outcome.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                completion.TrySetException(ex);
            }
        }

        public Task<bool> IsFirstApplicationStartAsync(CancellationToken cancellationToken)
        {
            CheckDisposed();
            return SecurityManager.IsNeverStartedAsync(cancellationToken);
        }

        public async Task<bool> ChangeApplicationPasswordAsync(string currentPassword, string newPassword, CancellationToken cancellationToken = default)
        {
            CheckDisposed();
            try
            {
                await SecurityManager.ChangePasswordAsync(currentPassword, newPassword, cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (DataBasePasswordException)
            {
                return false;
            }
        }

        public Task<bool> ExistsAccountWithEmailAddressAsync(EmailAddress email, CancellationToken cancellationToken)
        {
            CheckDisposed();
            return DataStorage.ExistsAccountWithEmailAddressAsync(email, cancellationToken);
        }

        public Task<Account> GetAccountAsync(EmailAddress email, CancellationToken cancellationToken)
        {
            CheckDisposed();
            return DataStorage.GetAccountAsync(email, cancellationToken);
        }

        public Task<List<Account>> GetAccountsAsync(CancellationToken cancellationToken)
        {
            CheckDisposed();
            return DataStorage.GetAccountsAsync(cancellationToken);
        }

        public async Task<IReadOnlyList<CompositeAccount>> GetCompositeAccountsAsync(CancellationToken cancellationToken)
        {
            CheckDisposed();
            var groups = await DataStorage.GetAccountGroupsAsync(cancellationToken).ConfigureAwait(false);
            var accounts = await DataStorage.GetAccountsAsync(cancellationToken).ConfigureAwait(false);
            CheckDisposed();
            var groupIds = new HashSet<int>(groups.Select(x => x.Id));
            var result = new List<CompositeAccount>();
            foreach (var group in accounts.GroupBy(x => x.GroupId))
            {
                if (group.Key == 0)
                {
                    foreach (var account in group)
                    {
                        result.Add(CreateCompositeAccount(new[] { account }));
                    }
                }
                else
                {
                    var members = group.ToList();
                    if (!groupIds.Contains(group.Key))
                    {
                        foreach (var account in members)
                        {
                            account.GroupId = 0;
                        }
                    }
                    result.Add(CreateCompositeAccount(members));
                }
            }
            return result;
        }

        private CompositeAccount CreateCompositeAccount(IReadOnlyList<Account> accounts)
        {
            var folders = accounts.SelectMany(x => x.FoldersStructure)
                .GroupBy(x => x.FullName, StringComparer.OrdinalIgnoreCase)
                .Select(x => new CompositeFolder(x.ToList(), RunAccountServiceAsync)).ToList();
            var inboxes = accounts.SelectMany(account => account.FoldersStructure.Where(x => x.Id == account.DefaultInboxFolderId)).ToList();
            return new CompositeAccount(folders, accounts, new CompositeFolder(inboxes, RunAccountServiceAsync));
        }

        private async Task<CompositeFolder> GetAllAccountsInboxAsync(CancellationToken cancellationToken)
        {
            var accounts = await GetAccountsAsync(cancellationToken).ConfigureAwait(false);
            CheckDisposed();
            var folders = accounts.SelectMany(x => x.FoldersStructure.Where(folder => folder.IsInbox)).ToList();
            return new CompositeFolder(folders, RunAccountServiceAsync);
        }

        public Task<IAccountService> GetAccountServiceAsync(EmailAddress email, CancellationToken cancellationToken)
        {
            return GetAccountServiceAsync(email, 0, cancellationToken);
        }

        private async Task<IAccountService> GetAccountServiceAsync(EmailAddress email, int accountId, CancellationToken cancellationToken,
            AccountScheduler checking = null)
        {
            while (true)
            {
                long version;
                Task change;
                lock (_lifecycleLock)
                {
                    if (checking != null && !IsCurrentAccountSchedulerLocked(email, checking))
                    {
                        return null;
                    }
                    CheckDisposed();
                    change = checking == null ? GetIncomingSourceChangeLocked(email, accountId) : null;
                    version = _accountMembershipVersion;
                }
                if (change != null)
                {
                    await WaitForCompletionAsync(change, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                Account account;
                try
                {
                    account = await (checking == null
                        ? GetAccountAsync(email, cancellationToken)
                        : DataStorage.GetAccountAsync(email, cancellationToken)).ConfigureAwait(false);
                }
                catch (AccountIsNotExistInDatabaseException) when (checking != null)
                {
                    return null;
                }
                if (accountId == 0 && checking == null)
                {
                    accountId = account.Id;
                }
                if (account.Id != accountId)
                {
                    if (checking != null)
                    {
                        return null;
                    }
                    throw new AccountIsNotExistInDatabaseException();
                }
                lock (_lifecycleLock)
                {
                    if (checking != null && !IsCurrentAccountSchedulerLocked(email, checking))
                    {
                        return null;
                    }
                    CheckDisposed();
                    if (version != _accountMembershipVersion)
                    {
                        continue;
                    }
                    CheckSchedulerRegistrationLocked(email);
                    if (AccountServiceCache.TryGetValue(email, out var cached) && !cached.IsClosing && cached.Matches(account))
                    {
                        return cached;
                    }
                }
                var prepared = PrepareAccountService(account, expectedVersion: version, checking: checking);
                OwnedAccountService retired = null;
                try
                {
                    lock (_lifecycleLock)
                    {
                        if (checking != null && !IsCurrentAccountSchedulerLocked(email, checking))
                        {
                            return null;
                        }
                        CheckDisposed();
                        if (version != _accountMembershipVersion)
                        {
                            continue;
                        }
                        var service = PublishAccountServiceLocked(prepared, out retired);
                        if (service != null)
                        {
                            return service;
                        }
                    }
                }
                finally
                {
                    await DiscardPreparationAsync(prepared).ConfigureAwait(false);
                    if (retired != null)
                    {
                        _ = RetireAccountServiceAsync(retired);
                    }
                }
            }
        }



        private OwnedAccountService RemoveAccountServiceByKey(EmailAddress key)
        {
            if (!AccountServiceCache.TryRemove(key, out var service))
            {
                return null;
            }
            service.StopAdmission();
            return service;
        }

        private Task GetIncomingSourceChangeLocked(EmailAddress email, int accountId)
        {
            var update = accountId == 0
                ? _accountUpdates.Values.FirstOrDefault(x => x.ChangesSource && x.Email.Equals(email))
                : _accountUpdates.TryGetValue(accountId, out var current) ? current : null;
            if (update == null || !update.ChangesSource)
            {
                return null;
            }
            CheckLifecycleReentryLocked();
            return update.Completion.Task;
        }

        private async Task WaitForIncomingSourceChangesAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                Task[] pending;
                lock (_lifecycleLock)
                {
                    CheckDisposed();
                    var updates = _accountUpdates.Values.Where(x => x.ChangesSource).ToArray();
                    if (updates.Length != 0)
                    {
                        CheckLifecycleReentryLocked();
                    }
                    pending = updates.Select(x => x.Completion.Task).ToArray();
                }
                if (pending.Length == 0)
                {
                    return;
                }
                await WaitForCompletionAsync(Task.WhenAll(pending), cancellationToken).ConfigureAwait(false);
            }
        }

        private static async Task WaitForCompletionAsync(Task task, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!cancellationToken.CanBeCanceled)
            {
                await task.ConfigureAwait(false);
                return;
            }
            var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(() => canceled.TrySetResult(true)))
            {
                await Task.WhenAny(task, canceled.Task).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                await task.ConfigureAwait(false);
            }
        }

        private async Task<(Account Original, AccountUpdate Update)> BeginAccountUpdateAsync(Account account, OAuthUpdateMode oauthMode, bool restoreAuthorization,
            CancellationToken cancellationToken)
        {
            int accountId = restoreAuthorization ? 0 : account.Id;
            while (true)
            {
                long version;
                lock (_lifecycleLock)
                {
                    CheckDisposed();
                    CheckSchedulerRegistrationLocked(account.Email);
                    version = _accountMembershipVersion;
                }
                var original = await DataStorage.GetAccountAsync(account.Email, cancellationToken).ConfigureAwait(false);
                if (accountId == 0)
                {
                    accountId = original.Id;
                }
                if (accountId != original.Id)
                {
                    throw new AccountIsNotExistInDatabaseException();
                }
                account.Id = accountId;
                Task pending;
                lock (_lifecycleLock)
                {
                    CheckDisposed();
                    CheckSchedulerRegistrationLocked(account.Email);
                    if (version != _accountMembershipVersion)
                    {
                        continue;
                    }
                    if (_accountUpdates.TryGetValue(accountId, out var current))
                    {
                        CheckLifecycleReentryLocked();
                        pending = current.Completion.Task;
                    }
                    else
                    {
                        var services = _ownedAccountServices.Where(x => x.AccountId == accountId).ToArray();
                        bool changesSource = !OwnedAccountService.HaveSameIncomingSource(original, account) || services.Any(x => !x.HasSameIncomingSource(account));
                        if (changesSource)
                        {
                            CheckLifecycleReentryLocked();
                        }
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!restoreAuthorization &&
                            oauthMode == OAuthUpdateMode.PreserveCurrent &&
                            original.AuthData is OAuth2Data &&
                            account.AuthData is BasicAuthData)
                        {
                            throw new ArgumentException(
                                "Basic credentials conflict with the saved OAuth authorization in PreserveCurrent mode.",
                                nameof(account));
                        }
                        Task check = Task.CompletedTask;
                        if (changesSource)
                        {
                            if (AccountSchedulers.TryGetValue(account.Email, out var registration))
                            {
                                check = registration.Scheduler.GetActionTask();
                            }
                            foreach (var service in services)
                            {
                                service.StopAdmission();
                            }
                            AccountServiceCache.TryRemove(account.Email, out OwnedAccountService _);
                        }
                        var update = new AccountUpdate(original, changesSource, changesSource ? services : Array.Empty<OwnedAccountService>(), check);
                        _accountUpdates.Add(accountId, update);
                        ++_accountMembershipVersion;
                        return (original, update);
                    }
                }
                await WaitForCompletionAsync(pending, cancellationToken).ConfigureAwait(false);
            }
        }

        private void CompleteAccountUpdateLocked(AccountUpdate update)
        {
            if (_accountUpdates.TryGetValue(update.AccountId, out var current) && ReferenceEquals(current, update))
            {
                _accountUpdates.Remove(update.AccountId);
                ++_accountMembershipVersion;
                update.Completion.TrySetResult(true);
            }
        }

        private async Task WaitForPreviousCheckAsync(Task check)
        {
            try
            {
                await check.ConfigureAwait(false);
            }
#pragma warning disable CA1031 // The completed check owns its error; a source change only waits for its completion.
            catch (Exception ex)
            {
                this.Log().LogDebug(ex, "The previous account check finished with an error before a source change");
            }
#pragma warning restore CA1031
        }

        private ServicePreparation PrepareAccountService(Account account, long expectedVersion,
            AccountUpdate updating = null, AccountScheduler checking = null)
        {
            OwnedAccountService owned;
            lock (_lifecycleLock)
            {
                if (checking != null && !IsCurrentAccountSchedulerLocked(account.Email, checking))
                {
                    return null;
                }
                CheckDisposed();
                if (_accountUpdates.TryGetValue(account.Id, out var update) && update.ChangesSource && !ReferenceEquals(update, updating))
                {
                    return null;
                }
                if (expectedVersion != _accountMembershipVersion)
                {
                    return null;
                }
                CheckSchedulerRegistrationLocked(account.Email);
                if (AccountServiceCache.TryGetValue(account.Email, out var current) && !current.IsClosing && current.Matches(account))
                {
                    return new ServicePreparation(current, false);
                }
                owned = new OwnedAccountService(account);
                _ownedAccountServices.Add(owned);
            }
            IMailBox mailbox = null;
            var previousPreparation = _preparingAccountService.Value;
            _preparingAccountService.Value = owned;
            try
            {
                var protector = SecurityManager.GetMessageProtector();
                mailbox = CreateMailBox(account);
                var service = new AccountService(account, DataStorage, mailbox, protector);
                SubscribeOnServiceEvents(service);
                owned.Initialize(service, mailbox);
                return new ServicePreparation(owned, true);
            }
            catch
            {
                owned.Initialize(null, mailbox);
                _ = RetireAccountServiceAsync(owned);
                throw;
            }
            finally
            {
                _preparingAccountService.Value = previousPreparation;
            }
        }

        private OwnedAccountService PublishAccountServiceLocked(ServicePreparation prepared, out OwnedAccountService retired,
            AccountUpdate updating = null)
        {
            retired = null;
            CheckDisposed();
            if (prepared == null)
            {
                return null;
            }
            var candidate = prepared.Service;
            if (_accountUpdates.TryGetValue(candidate.AccountId, out var update) && update.ChangesSource && !ReferenceEquals(update, updating))
            {
                return null;
            }
            var email = candidate.Account.Email;
            CheckSchedulerRegistrationLocked(email);
            if (AccountServiceCache.TryGetValue(email, out var current) && !current.IsClosing && current.Matches(candidate.Account))
            {
                if (ReferenceEquals(current, candidate))
                {
                    prepared.Retained = true;
                }
                return current;
            }
            if (candidate.IsClosing)
            {
                return null;
            }
            (CredentialsManager as CredentialsManagement.CredentialsManager)?.AcceptAccount(candidate.Account);
            retired = RemoveAccountServiceByKey(email);
            AccountServiceCache[email] = candidate;
            ++_accountMembershipVersion;
            prepared.Retained = true;
            return candidate;
        }

        private Task DiscardPreparationAsync(ServicePreparation prepared)
        {
            return prepared != null && prepared.Created && !prepared.Retained ? RetireAccountServiceAsync(prepared.Service) : Task.CompletedTask;
        }

        private async Task RetireAccountServiceAsync(OwnedAccountService service)
        {
            try
            {
                await service.CloseAsync().ConfigureAwait(false);
            }
#pragma warning disable CA1031 // Log every close failure; retain shutdown failures for the terminal cleanup owner.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                lock (_lifecycleLock)
                {
                    if (_isDisposed && !_serviceCleanupFailures.Contains(ex))
                    {
                        _serviceCleanupFailures.Add(ex);
                    }
                }
                this.Log().LogError(ex, "An error occurred while closing an account mailbox");
            }
            finally
            {
                lock (_lifecycleLock)
                {
                    _ownedAccountServices.Remove(service);
                }
            }
        }

        private async Task CloseAccountServicesAsync()
        {
            OwnedAccountService[] services;
            lock (_lifecycleLock)
            {
                services = _ownedAccountServices.ToArray();
                foreach (var service in services)
                {
                    service.StopAdmission();
                }
                AccountServiceCache.Clear();
            }
            await Task.WhenAll(services.Select(RetireAccountServiceAsync)).ConfigureAwait(false);
            List<Exception> failures;
            lock (_lifecycleLock)
            {
                failures = _serviceCleanupFailures.ToList();
                _serviceCleanupFailures.Clear();
            }
            ThrowFailures(failures);
        }

        private void SubscribeOnServiceEvents(IAccountService accountService)
        {
            accountService.MessageDeleted += OnMessageDeleted;
            accountService.MessagesIsReadChanged += (sender, args) => MessagesIsReadChanged?.Invoke(sender, args);
            accountService.MessagesIsFlaggedChanged += (sender, args) => MessagesIsFlaggedChanged?.Invoke(sender, args);
            accountService.UnreadMessagesReceived += (sender, args) => UnreadMessagesReceived?.Invoke(sender, args);
        }

        private IMailBox CreateMailBox(Account account)
        {
            return MailBoxFactory.CreateMailBox(account);
        }

        public async Task AddAccountAsync(Account account, CancellationToken cancellationToken = default)
        {
            CheckDisposed();
            if (account is null)
            {
                throw new ArgumentNullException(nameof(account));
            }

            var email = account.Email;
            var addition = BeginAccountAddition(email);
            var previous = _executingAccountAdditions.Value;
            _executingAccountAdditions.Value = (previous ?? Array.Empty<TaskCompletionSource<bool>>()).Concat(new[] { addition }).ToArray();
            try
            {
                if (await ExistsAccountWithEmailAddressAsync(email, cancellationToken).ConfigureAwait(false))
                {
                    throw new AccountAlreadyExistInDatabaseException();
                }

                var login = account.AuthData is OAuth2Data
                    ? (CredentialsManager as CredentialsManagement.CredentialsManager)?.GetLoginAuthorization(account)
                    : null;
                using (var mailBox = CreateMailBox(account))
                {
                    await IncreaseDecentralizedAccountIndexIfNeededAsync(account, cancellationToken).ConfigureAwait(false);
                    await AccountService.TryToAccountUpdateFolderStructureAsync(account, mailBox, cancellationToken).ConfigureAwait(false);
                }
                await AddAccountToStorageAsync(account, addition, login, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                EndAccountAddition(email, addition);
                _executingAccountAdditions.Value = previous;
            }
        }

        private TaskCompletionSource<bool> BeginAccountAddition(EmailAddress email)
        {
            lock (_lifecycleLock)
            {
                CheckDisposed();
                if (_accountAdditions.ContainsKey(email) || _accountDeletions.ContainsKey(email))
                {
                    throw new InvalidOperationException("An account operation is already in progress for this address.");
                }
                var addition = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _accountAdditions.Add(email, addition);
                ++_accountMembershipVersion;
                return addition;
            }
        }

        private void EndAccountAddition(EmailAddress email, TaskCompletionSource<bool> addition)
        {
            lock (_lifecycleLock)
            {
                CompleteAccountAdditionLocked(email, addition);
            }
        }

        private void CompleteAccountAdditionLocked(EmailAddress email, TaskCompletionSource<bool> addition)
        {
            if (addition != null && _accountAdditions.TryGetValue(email, out var current) && ReferenceEquals(current, addition))
            {
                _accountAdditions.Remove(email);
                ++_accountMembershipVersion;
                addition.TrySetResult(true);
            }
        }

        private void CheckSchedulerRegistrationLocked(EmailAddress email, AccountDeletion restoring = null)
        {
            if (_accountDeletions.TryGetValue(email, out var deletion) && !ReferenceEquals(deletion, restoring))
            {
                throw new InvalidOperationException("The account is being deleted; only its deletion owner may restore synchronization.");
            }
        }

        private async Task IncreaseDecentralizedAccountIndexIfNeededAsync(Account account, CancellationToken cancellationToken)
        {
            if (account.Type == MailBoxType.Dec)
            {
                switch (account.Email.Network)
                {
                    case NetworkType.Eppie:
                        await IncreaseEppieAccountIndexAsync(account, cancellationToken).ConfigureAwait(false);
                        break;
                    case NetworkType.Bitcoin:
                        await IncreaseBitcoinAccountIndexAsync(account, cancellationToken).ConfigureAwait(false);
                        break;
                    case NetworkType.Ethereum:
                        await IncreaseEthereumAccountIndexAsync(account, cancellationToken).ConfigureAwait(false);
                        break;
                    default:
                        throw new NotSupportedException($"Unsupported network type: {account.Email.Network}");
                }
            }
        }

        private async Task IncreaseEppieAccountIndexAsync(Account account, CancellationToken cancellationToken)
        {
            var settings = await DataStorage.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
            var index = settings.EppieAccountCounter;

            if (index != account.DecentralizedAccountIndex)
            {
                throw new InvalidOperationException($"Decentralized account index mismatch. Expected: {account.DecentralizedAccountIndex}, Actual: {index}");
            }

            index++;
            settings.EppieAccountCounter = index;
            await DataStorage.SetSettingsAsync(settings, cancellationToken).ConfigureAwait(false);
        }

        private async Task IncreaseBitcoinAccountIndexAsync(Account account, CancellationToken cancellationToken)
        {
            var settings = await DataStorage.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
            var index = settings.BitcoinAccountCounter;

            if (index != account.DecentralizedAccountIndex)
            {
                throw new InvalidOperationException($"Decentralized account index mismatch. Expected: {account.DecentralizedAccountIndex}, Actual: {index}");
            }

            index++;
            settings.BitcoinAccountCounter = index;
            await DataStorage.SetSettingsAsync(settings, cancellationToken).ConfigureAwait(false);

        }

        private async Task IncreaseEthereumAccountIndexAsync(Account account, CancellationToken cancellationToken)
        {
            var settings = await DataStorage.GetSettingsAsync(cancellationToken).ConfigureAwait(false);
            var index = settings.EthereumAccountCounter;

            if (index != account.DecentralizedAccountIndex)
            {
                throw new InvalidOperationException($"Decentralized account index mismatch. Expected: {account.DecentralizedAccountIndex}, Actual: {index}");
            }
            index++;
            settings.EthereumAccountCounter = index;
            await DataStorage.SetSettingsAsync(settings, cancellationToken).ConfigureAwait(false);
        }

        private async Task AddAccountToStorageAsync(Account account, TaskCompletionSource<bool> addition,
            CredentialsManagement.CredentialsManager.OAuthAuthorization login = null, CancellationToken cancellationToken = default)
        {
            CredentialsManagement.CredentialsManager.OAuthLoginAcceptance acceptance = null;
            try
            {
                if (login != null)
                {
                    var manager = (CredentialsManagement.CredentialsManager)CredentialsManager;
                    acceptance = await manager.LockLoginAsync(login, cancellationToken).ConfigureAwait(false);
                    account.AuthData = acceptance.Data;
                }
                lock (_lifecycleLock)
                {
                    CheckDisposed();
                }
                await DataStorage.AddAccountAsync(account, cancellationToken).ConfigureAwait(false);
                acceptance?.Commit(account.Id);
            }
            finally
            {
                acceptance?.Dispose();
            }
            await SecurityManager.CreateDefaultPgpKeysAsync(account).ConfigureAwait(false);

            int accountId = account.Id;
            while (true)
            {
                long version;
                Task change;
                lock (_lifecycleLock)
                {
                    CheckDisposed();
                    change = GetIncomingSourceChangeLocked(account.Email, accountId);
                    version = _accountMembershipVersion;
                }
                if (change != null)
                {
                    await WaitForCompletionAsync(change, CancellationToken.None).ConfigureAwait(false);
                    continue;
                }
                var stored = await DataStorage.GetAccountAsync(account.Email, CancellationToken.None).ConfigureAwait(false);
                if (stored.Id != accountId)
                {
                    throw new AccountIsNotExistInDatabaseException();
                }
                lock (_lifecycleLock)
                {
                    CheckDisposed();
                    if (version != _accountMembershipVersion)
                    {
                        continue;
                    }
                    if (login == null)
                    {
                        (CredentialsManager as CredentialsManagement.CredentialsManager)?.AcceptAccount(stored, true);
                    }
                    AddAndStartAccountScheduler(stored);
                    CompleteAccountAdditionLocked(account.Email, addition);
                    break;
                }
            }

            AccountAdded?.Invoke(this, new AccountEventArgs(account));
        }

        public async Task DeleteAccountAsync(Account account, CancellationToken cancellationToken)
        {
            lock (_lifecycleLock)
            {
                CheckLifecycleReentryLocked();
                if (account != null)
                {
                    CheckSchedulerRegistrationLocked(account.Email);
                }
                CheckDisposed();
            }
            if (account is null)
            {
                throw new ArgumentNullException(nameof(account));
            }
            cancellationToken.ThrowIfCancellationRequested();
            var email = account.Email;
            int accountId = account.Id;
            while (true)
            {
                long version;
                lock (_lifecycleLock)
                {
                    CheckDisposed();
                    CheckAccountAdditionLocked(email);
                    CheckSchedulerRegistrationLocked(email);
                    version = _accountMembershipVersion;
                }
                var stored = await DataStorage.GetAccountAsync(email, cancellationToken).ConfigureAwait(false);
                if (accountId == 0)
                {
                    accountId = stored.Id;
                }
                if (stored.Id != accountId)
                {
                    throw new AccountIsNotExistInDatabaseException();
                }
                AccountDeletion deletion;
                SchedulerStop[] stops;
                lock (_lifecycleLock)
                {
                    CheckDisposed();
                    CheckAccountAdditionLocked(email);
                    CheckSchedulerRegistrationLocked(email);
                    if (version != _accountMembershipVersion)
                    {
                        continue;
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    deletion = new AccountDeletion(stored, _ownedAccountServices.Where(x => x.AccountId == accountId).ToArray());
                    _accountDeletions.Add(email, deletion);
                    RemoveAccountServiceByKey(email);
                    foreach (var service in deletion.Services)
                    {
                        service.StopAdmission();
                    }
                    ++_accountMembershipVersion;
                    if (AccountSchedulers.TryRemove(email, out var registration))
                    {
                        deletion.NeedsScheduler = true;
                        _ownedSchedulers.Add(registration.Scheduler);
                        RegisterSchedulerStopLocked(registration.Scheduler, email);
                    }
                    stops = _schedulerStops.Values.Where(x => x.Email.Equals(email)).ToArray();
                }
                await CompleteAccountDeletionAsync(deletion, stops).ConfigureAwait(false);
                return;
            }
        }

        private void CheckAccountAdditionLocked(EmailAddress email)
        {
            if (_accountAdditions.ContainsKey(email))
            {
                throw new InvalidOperationException("An account is being added or restored for this address.");
            }
        }



        private async Task CompleteAccountDeletionAsync(AccountDeletion deletion, SchedulerStop[] stops)
        {
            var previous = _executingAccountDeletion.Value;
            _executingAccountDeletion.Value = deletion;
            Exception failure = null;
            try
            {
                try
                {
                    try
                    {
                        await StopSchedulersAsync(stops).ConfigureAwait(false);
                    }
                    finally
                    {
                        try
                        {
                            await (DeliveryTransportFactory?.CloseAccountAsync(deletion.Account, CancellationToken.None) ?? Task.CompletedTask).ConfigureAwait(false);
                        }
                        finally
                        {
                            await Task.WhenAll(deletion.Services.Select(RetireAccountServiceAsync)).ConfigureAwait(false);
                        }
                    }
                    try
                    {
                        await DataStorage.DeleteAccountAsync(deletion.Account, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (AccountDeletionCommittedException ex)
                    {
                        failure = ex.InnerException ?? ex;
                    }
                }
                catch
                {
                    bool restore;
                    lock (_lifecycleLock)
                    {
                        restore = deletion.NeedsScheduler;
                        // Initialization either delegates recovery here or observes a completed operation and reloads its snapshot.
                        if (!restore)
                        {
                            CompleteAccountDeletionLocked(deletion);
                        }
                    }
                    if (restore)
                    {
                        await RestoreAccountSchedulerAsync(deletion).ConfigureAwait(false);
                    }
                    throw;
                }

                lock (_lifecycleLock)
                {
                    ++_accountMembershipVersion;
                }
                var cleanupFailures = new List<Exception>();
                TryCleanup(() => SecurityManager.RemovePgpKeys(deletion.Account), cleanupFailures);
                TryCleanup(() => AccountDeleted?.Invoke(this, new AccountEventArgs(deletion.Account)), cleanupFailures);
                if (failure == null)
                {
                    failure = GetFailure(cleanupFailures);
                }
                else
                {
                    foreach (var cleanupFailure in cleanupFailures)
                    {
                        this.Log().LogError(cleanupFailure, "An account cleanup failed after a committed deletion notification failure");
                    }
                }
                if (failure != null)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                }
            }
            finally
            {
                _executingAccountDeletion.Value = previous;
                lock (_lifecycleLock)
                {
                    CompleteAccountDeletionLocked(deletion);
                }
            }
        }

        private void CompleteAccountDeletionLocked(AccountDeletion deletion)
        {
            if (!deletion.Completion.Task.IsCompleted)
            {
                _accountDeletions.Remove(deletion.Email);
                ++_accountMembershipVersion;
                deletion.Completion.TrySetResult(true);
            }
        }

        private async Task RestoreAccountSchedulerAsync(AccountDeletion deletion)
        {
            try
            {
                while (true)
                {
                    long version;
                    Task change;
                    lock (_lifecycleLock)
                    {
                        if (_isDisposed)
                        {
                            return;
                        }
                        change = GetIncomingSourceChangeLocked(deletion.Email, deletion.AccountId);
                        version = _accountMembershipVersion;
                    }
                    if (change != null)
                    {
                        await WaitForCompletionAsync(change, CancellationToken.None).ConfigureAwait(false);
                        continue;
                    }
                    var account = await DataStorage.GetAccountAsync(deletion.Email, CancellationToken.None).ConfigureAwait(false);
                    if (account.Id != deletion.AccountId)
                    {
                        return;
                    }
                    lock (_lifecycleLock)
                    {
                        if (_isDisposed || AccountSchedulers.ContainsKey(deletion.Email) ||
                            !_accountDeletions.TryGetValue(deletion.Email, out var current) || !ReferenceEquals(current, deletion))
                        {
                            return;
                        }
                        if (version != _accountMembershipVersion)
                        {
                            continue;
                        }
                        AddAndStartAccountScheduler(account, deletion);
                        CompleteAccountDeletionLocked(deletion);
                        return;
                    }
                }
            }
#pragma warning disable CA1031 // Preserve the original deletion error if synchronization cannot be restored.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                this.Log().LogError(ex, "An error occurred while restoring account synchronization after an account deletion failure");
            }
        }

        public async Task CheckForNewMessagesInFolderAsync(CompositeFolder folder, CancellationToken cancellationToken = default)
        {
            CheckDisposed();
            Debug.Assert(folder != null);

            try
            {
                var uniqueFolders = folder.Children
                    .GroupBy(f => f.AccountId)
                    .Select(g => g.First());

                var tasks = uniqueFolders.Select(async item =>
                {
                    await CheckForNewMessagesForceAsync(item.Email, item.AccountId, cancellationToken).ConfigureAwait(false);
                });

                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // ignore
            }
        }

        private async Task LoadNewMessagesAsync(Folder folder, IAccountService accountService, CancellationToken cancellationToken)
        {
            var messages = await accountService.ReceiveNewMessagesInFolderAsync(folder, cancellationToken)
                                               .ConfigureAwait(true);
            var receivedMessages = new List<ReceivedMessageInfo>(messages.Select(m => new ReceivedMessageInfo(m)));

            if (receivedMessages.Count > 0)
            {
                MessagesReceived?.Invoke(this, new MessagesReceivedEventArgs(receivedMessages));
            }
        }

        public async Task CheckForNewInboxMessagesAsync(CancellationToken cancellationToken = default)
        {
            CheckDisposed();

            var accounts = await GetAccountsAsync(cancellationToken).ConfigureAwait(true);
            var tasks = accounts.Select(x => CheckForNewMessagesForceAsync(x.Email, x.Id, cancellationToken)).ToArray();
            await Task.WhenAll(tasks).ConfigureAwait(true);
        }

        private void OnMessageDeleted(object sender, MessageDeletedEventArgs args)
        {
            try
            {
                this.Log().LogDebug("OnMessageDeleted {Folder}, uid = {MessageID}", args.Folder.FullName, args.MessageID);
                MessageDeleted?.Invoke(sender, args);
            }
#pragma warning disable CA1031 // Do not catch general exception types
            catch (Exception ex)
#pragma warning restore CA1031 // Do not catch general exception types
            {
                RegisterException(ex, "An error occurred while deleting the message");
            }
        }

        private void RegisterExceptions(IEnumerable<Exception> exceptions, string message)
        {
            foreach (var ex in exceptions)
            {
                RegisterException(ex, message);
            }
        }

        private void RegisterException(Exception ex, string message, bool silent = false)
        {
            if (ex is OperationCanceledException ||
                ex is ObjectDisposedException ||
                ex is DataBaseResetException)
            {
                return;
            }

            this.Log().LogError(ex, "Error details: {Details}", message);

            if (!silent)
            {
                ExceptionOccurred?.Invoke(this, new ExceptionEventArgs(ex));
            }
        }

        private async Task RestoreAccountFromBackupAsync(Account account)
        {
            var email = account.Email;
            var addition = BeginAccountAddition(email);
            var previous = _executingAccountAdditions.Value;
            _executingAccountAdditions.Value = (previous ?? Array.Empty<TaskCompletionSource<bool>>()).Concat(new[] { addition }).ToArray();
            try
            {
                var isAccountExist = await DataStorage.ExistsAccountWithEmailAddressAsync(email).ConfigureAwait(false);
                if (isAccountExist)
                {
                    await UpdateAccountCoreAsync(account, addition, OAuthUpdateMode.PreserveCurrent, CancellationToken.None, restoreAuthorization: true).ConfigureAwait(false);
                }
                else
                {
                    await AddAccountToStorageAsync(account, addition).ConfigureAwait(false);
                }
            }
            finally
            {
                EndAccountAddition(email, addition);
                _executingAccountAdditions.Value = previous;
            }
        }

        public async Task CreateHybridAccountAsync(Account account, CancellationToken cancellationToken)
        {
            CheckDisposed();

            if (account is null)
            {
                throw new ArgumentNullException(nameof(account));
            }

            var email = account.Email;

            var deckey = await SecurityManager.GetEmailPublicKeyStringAsync(email, cancellationToken).ConfigureAwait(false);
            var hybridAddress = email.MakeHybrid(deckey);

            if (await DataStorage.ExistsAccountWithEmailAddressAsync(hybridAddress, cancellationToken).ConfigureAwait(false))
            {
                // we already have created hybrid account
                return;
            }

            if (account.GroupId == 0)
            {
                var group = new AccountGroup() { Name = email.Name };
                await DataStorage.AddAccountGroupAsync(group, cancellationToken).ConfigureAwait(false);
                account.GroupId = group.Id;
                await DataStorage.UpdateAccountAsync(account, cancellationToken).ConfigureAwait(false);
            }

            var decAccount = new Account()
            {
                Email = hybridAddress,
                IsBackupAccountSettingsEnabled = true,
                IsBackupAccountMessagesEnabled = true,
                GroupId = account.GroupId,
                Type = MailBoxType.Hybrid
            };

            await AddAccountAsync(decAccount, cancellationToken).ConfigureAwait(false);
        }

        public Task UpdateAccountAsync(Account account, OAuthUpdateMode oauthMode, CancellationToken cancellationToken = default)
        {
            return UpdateAccountCoreAsync(account, null, oauthMode, cancellationToken);
        }

        private async Task UpdateAccountCoreAsync(Account account, TaskCompletionSource<bool> addition, OAuthUpdateMode oauthMode, CancellationToken cancellationToken, bool restoreAuthorization = false)
        {
            if (account is null)
            {
                throw new ArgumentNullException(nameof(account));
            }
            lock (_lifecycleLock)
            {
                // Cancellation callbacks are synchronous; detect their reentry before the first await loses that context.
                if (_ownedAccountServices.Any(x => (account.Id == 0 ? x.Account.Email.Equals(account.Email) : x.AccountId == account.Id) && !x.HasSameIncomingSource(account)))
                {
                    CheckLifecycleReentryLocked();
                }
                _ = GetIncomingSourceChangeLocked(account.Email, account.Id);
                CheckDisposed();
                CheckSchedulerRegistrationLocked(account.Email);
            }
            if (oauthMode != OAuthUpdateMode.PreserveCurrent && oauthMode != OAuthUpdateMode.AcceptNewLogin)
            {
                throw new ArgumentOutOfRangeException(nameof(oauthMode));
            }
            var manager = _credentialsManager as CredentialsManagement.CredentialsManager;
            CredentialsManagement.CredentialsManager.OAuthAuthorization login = null;
            OAuth2Data confirmed = null;
            if (oauthMode == OAuthUpdateMode.AcceptNewLogin)
            {
                ValidateOAuthLogin(account, account.AuthData as OAuth2Data);
                // Retain the login itself before waiting; its token can rotate in the meantime.
                login = manager?.GetLoginAuthorization(account);
                var data = (OAuth2Data)account.AuthData;
                confirmed = new OAuth2Data
                {
                    AccountId = account.Id,
                    AuthAssistantId = data.AuthAssistantId,
                    RefreshToken = data.RefreshToken
                };
            }
            var (original, update) = await BeginAccountUpdateAsync(account, oauthMode, restoreAuthorization, cancellationToken).ConfigureAwait(false);
            var previousUpdate = _executingAccountUpdate.Value;
            _executingAccountUpdate.Value = update;
            try
            {
                if (update.ChangesSource)
                {
                    var closing = Task.WhenAll(update.Services.Select(RetireAccountServiceAsync));
                    // Old mail operations can need credentials, so acquire the login gate only after they finish.
                    await WaitForCompletionAsync(Task.WhenAll(closing, WaitForPreviousCheckAsync(update.Check)), cancellationToken).ConfigureAwait(false);
                }
                CredentialsManagement.CredentialsManager.OAuthLoginAcceptance acceptance = null;
                try
                {
                    bool replaceAuthorization;
                    if (restoreAuthorization && account.AuthData is OAuth2Data archived)
                    {
                        confirmed = archived;
                        replaceAuthorization = true;
                    }
                    else if (!restoreAuthorization && (account.AuthData is OAuth2Data || original.AuthData is OAuth2Data))
                    {
                        replaceAuthorization = oauthMode == OAuthUpdateMode.AcceptNewLogin;
                        if (replaceAuthorization)
                        {
                            if (login != null)
                            {
                                acceptance = await manager.LockLoginAsync(login, cancellationToken).ConfigureAwait(false);
                                confirmed = acceptance.Data;
                            }
                            ValidateOAuthLogin(account, confirmed);
                            var current = await DataStorage.GetAccountAsync(update.Email, cancellationToken).ConfigureAwait(false);
                            if (current.Id != update.AccountId || confirmed.AccountId != update.AccountId)
                            {
                                throw new AccountIsNotExistInDatabaseException();
                            }
                            account.AuthData = confirmed;
                        }
                    }
                    else
                    {
                        replaceAuthorization = !Equals(account.AuthData, original.AuthData);
                    }
                    lock (_lifecycleLock)
                    {
                        CheckDisposed();
                        CheckSchedulerRegistrationLocked(update.Email);
                    }
                    if (replaceAuthorization)
                    {
                        await DataStorage.UpdateAccountAuthAsync(account, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await DataStorage.UpdateAccountAsync(account, cancellationToken).ConfigureAwait(false);
                    }
                    if (confirmed != null)
                    {
                        lock (_lifecycleLock)
                        {
                            // Finish accepting the committed token even if caller cancellation or shutdown followed the write.
                            if (acceptance != null)
                            {
                                acceptance.Commit(update.AccountId);
                            }
                            else if (restoreAuthorization)
                            {
                                manager?.RestoreAccountAuthorization(account);
                            }
                            ++_accountMembershipVersion;
                        }
                    }
                }
                finally
                {
                    acceptance?.Dispose();
                }
                account = await PublishUpdatedAccountAsync(update, addition).ConfigureAwait(false);
            }
            finally
            {
                _executingAccountUpdate.Value = previousUpdate;
                lock (_lifecycleLock)
                {
                    CompleteAccountUpdateLocked(update);
                }
            }
            AccountUpdated?.Invoke(this, new AccountEventArgs(account));
        }

        private async Task<Account> PublishUpdatedAccountAsync(AccountUpdate update, TaskCompletionSource<bool> addition)
        {
            while (true)
            {
                long version;
                lock (_lifecycleLock)
                {
                    CheckDisposed();
                    CheckSchedulerRegistrationLocked(update.Email);
                    version = _accountMembershipVersion;
                }
                var stored = await DataStorage.GetAccountAsync(update.Email, CancellationToken.None).ConfigureAwait(false);
                if (stored.Id != update.AccountId)
                {
                    throw new AccountIsNotExistInDatabaseException();
                }
                lock (_lifecycleLock)
                {
                    CheckDisposed();
                    CheckSchedulerRegistrationLocked(update.Email);
                    if (version != _accountMembershipVersion)
                    {
                        continue;
                    }
                    if (AccountSchedulers.TryGetValue(update.Email, out var registration) && registration.AccountId == update.AccountId)
                    {
                        registration.Scheduler.Interval = TimeSpan.FromMinutes(stored.SynchronizationInterval).TotalMilliseconds;
                    }
                }
                var prepared = PrepareAccountService(stored, expectedVersion: version, updating: update);
                OwnedAccountService retired = null;
                try
                {
                    lock (_lifecycleLock)
                    {
                        CheckDisposed();
                        CheckSchedulerRegistrationLocked(update.Email);
                        if (version != _accountMembershipVersion)
                        {
                            continue;
                        }
                        var service = PublishAccountServiceLocked(prepared, out retired, updating: update);
                        if (service != null)
                        {
                            var account = service.Account;
                            CompleteAccountAdditionLocked(update.Email, addition);
                            CompleteAccountUpdateLocked(update);
                            UpdateSchedulerInterval(account);
                            return account;
                        }
                    }
                }
                finally
                {
                    await DiscardPreparationAsync(prepared).ConfigureAwait(false);
                    if (retired != null)
                    {
                        _ = RetireAccountServiceAsync(retired);
                    }
                }
            }

        }

        private static void ValidateOAuthLogin(Account account, OAuth2Data data)
        {
            if (account.Id <= 0)
            {
                throw new ArgumentException("Accepting an OAuth login requires a positive saved account ID.", nameof(account));
            }
            if (data == null || string.IsNullOrWhiteSpace(data.AuthAssistantId) || string.IsNullOrWhiteSpace(data.RefreshToken))
            {
                throw new ArgumentException("Accepting an OAuth login requires complete authorization data.", nameof(account));
            }
        }

        private void UpdateSchedulerInterval(Account account)
        {
            if (account is null)
            {
                return;
            }
            var interval = TimeSpan.FromMinutes(account.SynchronizationInterval).TotalMilliseconds;
            lock (_lifecycleLock)
            {
                CheckDisposed();
                if (AccountSchedulers.TryGetValue(account.Email, out var registration))
                {
                    if (registration.AccountId != account.Id)
                    {
                        throw new AccountIsNotExistInDatabaseException();
                    }
                    registration.Scheduler.Interval = interval;
                }
                else
                {
                    AddAndStartAccountScheduler(account);
                }
            }
        }

        private async Task RestoreMessagesFromBackupAsync(EmailAddress email, IReadOnlyList<FolderMessagesBackupContainer> messages)
        {
            var isAccountExist = await DataStorage
                        .ExistsAccountWithEmailAddressAsync(email)
                        .ConfigureAwait(false);

            if (isAccountExist)
            {
                await RestoreMessagesAsync(email, messages).ConfigureAwait(false);
            }
        }

        private async Task RestoreMessagesAsync(EmailAddress email, IReadOnlyList<FolderMessagesBackupContainer> messagesHolder, CancellationToken cancellationToken = default)
        {
            var account = await GetAccountAsync(email, cancellationToken).ConfigureAwait(false);
            await RunAccountServiceAsync(email, account.Id, async accountService =>
            {
                foreach (var messages in messagesHolder)
                {
                    var folder = account.FoldersStructure.FirstOrDefault(x => x.HasSameName(messages.FolderFullName));
                    if (folder is null)
                    {
                        continue;
                    }
                    await accountService.RestoreMessagesAsync(folder, messages.Messages, cancellationToken).ConfigureAwait(false);
                }
            }, cancellationToken).ConfigureAwait(false);
        }

        public void Dispose()
        {
            BeginDispose().GetAwaiter().GetResult();
        }

        internal Task BeginDispose()
        {
            TaskCompletionSource<bool> completion;
            SchedulerStop[] stops;
            Task reset;
            Task[] operations;
            lock (_lifecycleLock)
            {
                CheckShutdownReentryLocked();
                if (_disposeCompletion != null)
                {
                    return _disposeCompletion;
                }
                _isDisposed = true;
                completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _disposeCompletion = completion.Task;
                reset = _applicationResetCompletion;
                operations = GetAcceptedAccountOperationsLocked();
                stops = reset == null
                    ? PrepareAllSchedulerStopsLocked()
                    : Array.Empty<SchedulerStop>();
            }
            _ = CompleteDisposeAsync(reset, stops, operations, completion);
            return completion.Task;
        }

        private void CheckShutdownReentryLocked()
        {
            CheckLifecycleReentryLocked();
            var deletion = _executingAccountDeletion.Value;
            if (deletion != null && _accountDeletions.TryGetValue(deletion.Email, out var active) && ReferenceEquals(deletion, active))
            {
                throw new InvalidOperationException("An active account deletion must request reset or disposal through the core owner and return.");
            }
            var additions = _executingAccountAdditions.Value;
            if (additions != null && additions.Any(addition => _accountAdditions.Values.Any(x => ReferenceEquals(x, addition))))
            {
                throw new InvalidOperationException("An active account addition must request reset or disposal through the core owner and return.");
            }
        }

        private Task[] GetAcceptedAccountOperationsLocked()
        {
            return _accountAdditions.Values.Select(x => (Task)x.Task)
                .Concat(_accountUpdates.Values.Select(x => x.Completion.Task))
                .Concat(_accountDeletions.Values.Select(x => x.Completion.Task)).ToArray();
        }

        private async Task<bool> CompleteAccountWorkAsync(SchedulerStop[] stops, Task[] operations, List<Exception> failures)
        {
            try
            {
                await StopSchedulersAsync(stops).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // A stop failure must not skip accepted work or mailbox cleanup.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                failures.Add(ex);
            }
            await Task.WhenAll(operations).ConfigureAwait(false);
            Task closingServices = CloseAccountServicesAsync();
            bool deliveryDrained = await TryStopDeliveryAsync(failures).ConfigureAwait(false);
            try
            {
                await closingServices.ConfigureAwait(false);
            }
#pragma warning disable CA1031 // Every mailbox must finish before storage and credentials close.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                failures.Add(ex);
            }
            return deliveryDrained;
        }

        private async Task CompleteDisposeAsync(Task reset, SchedulerStop[] stops, Task[] operations, TaskCompletionSource<bool> completion)
        {
            var failures = new List<Exception>();
            TryCleanup(StopContactNotifications, failures);
            if (reset != null)
            {
                try
                {
                    await reset.ConfigureAwait(false);
                }
#pragma warning disable CA1031 // An accepted reset retains its own failure.
                catch (Exception)
                {
                }
#pragma warning restore CA1031
            }
            bool deliveryDrained = await CompleteAccountWorkAsync(stops, operations, failures).ConfigureAwait(false);
            if (deliveryDrained)
            {
                TryCleanup(_credentialsManager.Dispose, failures);
                TryCleanup(DataStorage.Dispose, failures);
            }
            var failure = GetFailure(failures);
            if (failure == null)
            {
                completion.TrySetResult(true);
            }
            else
            {
                try
                {
                    this.Log().LogError(failure, "An error occurred while disposing the core");
                }
                finally
                {
                    completion.TrySetException(failure);
                }
            }
        }

        private static void TryCleanup(Action cleanup, List<Exception> failures)
        {
            try
            {
                cleanup();
            }
#pragma warning disable CA1031 // Every owned resource must receive a cleanup attempt.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                failures.Add(ex);
            }
        }

        public Task<IEnumerable<Contact>> GetContactsAsync(CancellationToken cancellationToken = default)
        {
            CheckDisposed();
            return DataStorage.GetContactsAsync(cancellationToken);
        }

        public Task<IReadOnlyList<Contact>> GetContactsAsync(int count, Contact lastContact, ContactsSortOrder sortOrder, CancellationToken cancellationToken = default)
        {
            CheckDisposed();
            return DataStorage.GetContactsAsync(count, lastContact, sortOrder, cancellationToken);
        }

        public async Task SetContactNameAsync(EmailAddress contactEmail, string newName, CancellationToken cancellationToken = default)
        {
            CheckDisposed();

            if (contactEmail is null)
            {
                throw new ArgumentNullException(nameof(contactEmail));
            }

            if (await DataStorage.ExistsContactWithEmailAddressAsync(contactEmail, cancellationToken).ConfigureAwait(false))
            {
                var contact = await DataStorage.GetContactAsync(contactEmail, cancellationToken).ConfigureAwait(false);

                contact.FullName = newName;
                contact.Email = new EmailAddress(contact.Email.Address, newName);
                await DataStorage.UpdateContactAsync(contact, cancellationToken).ConfigureAwait(false);
            }
        }

        public async Task SetContactAvatarAsync(EmailAddress contactEmail, byte[] avatarBytes, int avatarWidth, int avatarHeight, CancellationToken cancellationToken = default)
        {
            CheckDisposed();
            if (await DataStorage.ExistsContactWithEmailAddressAsync(contactEmail, cancellationToken).ConfigureAwait(false))
            {
                await DataStorage.SetContactAvatarAsync(contactEmail, avatarBytes, avatarWidth, avatarHeight, cancellationToken).ConfigureAwait(false);
                var contact = await DataStorage.GetContactAsync(contactEmail, cancellationToken).ConfigureAwait(false);
                RaiseContactNotification(ContactChanged, this, new ContactChangedEventArgs(contact));
            }
        }

        public async Task RemoveContactAsync(EmailAddress contactEmail, CancellationToken cancellationToken = default)
        {
            CheckDisposed();
            if (await DataStorage.ExistsContactWithEmailAddressAsync(contactEmail, cancellationToken).ConfigureAwait(false))
            {
                await DataStorage.RemoveContactAsync(contactEmail, cancellationToken).ConfigureAwait(false);
                RaiseContactNotification(ContactDeleted, this, new ContactDeletedEventArgs(contactEmail));
            }
        }

        public async Task<IReadOnlyList<Message>> GetContactEarlierMessagesAsync(EmailAddress contactEmail, int count, Message lastMessage, CancellationToken cancellationToken = default)
        {
            CheckDisposed();
            var allFolder = await GetAllAccountsInboxAsync(cancellationToken).ConfigureAwait(false);
            return await GetFolderEarlierMessagesAsync(allFolder, count, lastMessage, (c, l, ct) => { return DataStorage.GetEarlierContactMessagesAsync(contactEmail, c, l, ct); }, cancellationToken).ConfigureAwait(false);
        }

        int _receiveBatchSize = 100;

        public async Task<IReadOnlyList<Message>> GetAllEarlierMessagesAsync(int count, Message lastMessage, CancellationToken cancellationToken = default)
        {
            CheckDisposed();
            var allFolder = await GetAllAccountsInboxAsync(cancellationToken).ConfigureAwait(true);
            return await GetFolderEarlierMessagesAsync(allFolder, count, lastMessage, cancellationToken).ConfigureAwait(true);
        }

        public async Task<IReadOnlyList<Message>> GetFolderEarlierMessagesAsync(Folder folder, int count, Message lastMessage, CancellationToken cancellationToken = default)
        {
            CheckDisposed();
            if (folder is null)
            {
                throw new ArgumentNullException(nameof(folder));
            }
            var compositeFolder = new CompositeFolder(new List<Folder>() { folder }, RunAccountServiceAsync);
            return await GetFolderEarlierMessagesAsync(compositeFolder, count, lastMessage, cancellationToken).ConfigureAwait(false);
        }

        public Task<IReadOnlyList<Message>> GetFolderEarlierMessagesAsync(CompositeFolder folder, int count, Message lastMessage, CancellationToken cancellationToken = default)
        {
            CheckDisposed();
            if (folder is null)
            {
                throw new ArgumentNullException(nameof(folder));
            }

            return GetFolderEarlierMessagesAsync(folder, count, lastMessage, (c, l, ct) => { return DataStorage.GetEarlierMessagesInFoldersAsync(folder.Folders, c, l, ct); }, cancellationToken);
        }

        delegate Task<IReadOnlyList<Message>> GetEarlierLocalMessages(int count, Message lastMessage, CancellationToken cancellationToken);

        private async Task<IReadOnlyList<Message>> GetFolderEarlierMessagesAsync(CompositeFolder folder, int count, Message lastMessage, GetEarlierLocalMessages func, CancellationToken cancellationToken)
        {
            var messages = new List<Message>(count);
            var storedMessages = await func(count, lastMessage, cancellationToken).ConfigureAwait(true);
            messages.AddRange(storedMessages);

            var storedMessagesCount = storedMessages.Count;
            if (storedMessagesCount == count)
            {
                return messages;
            }
            try
            {
                var loadedItems = await folder.ReceiveEarlierMessagesAsync(_receiveBatchSize, cancellationToken).ConfigureAwait(false);
                RegisterExceptions(folder.Exceptions, "An error occurred while retrieving earlier messages");
                var lastStoredMessage = storedMessagesCount == 0 ? lastMessage : storedMessages[storedMessagesCount - 1];
                messages.AddRange(await func(count - messages.Count, lastStoredMessage, cancellationToken).ConfigureAwait(true));

                if (loadedItems.Count > 0 && messages.Count == 0)
                {
                    // HACK this will allow us to detect that there are more items to load
                    // this is the most suitable and easy way to let know that there are no more items, without breaking tests and changing a bunch of interfaces
                    messages.Add(null);
                }
            }
            catch (ObjectDisposedException)
            {
                //ignore
            }
            catch (OperationCanceledException)
            {
                //ignore
            }
            catch (DataBaseResetException)
            {
                // Storage reset interrupted loading earlier messages.
            }

            return messages;
        }

        public async Task<int> GetUnreadCountForAllAccountsInboxAsync(CancellationToken cancellationToken)
        {
            CheckDisposed();
            var unreadCount = 0;

            var accounts = await GetCompositeAccountsAsync(cancellationToken).ConfigureAwait(false);
            foreach (var account in accounts)
            {
                unreadCount += await account.DefaultInboxFolder.GetUnreadMessagesCountAsync(cancellationToken).ConfigureAwait(false);
            }

            Debug.Assert(unreadCount >= 0);
            return unreadCount;
        }

        public Task<IReadOnlyDictionary<EmailAddress, int>> GetUnreadMessagesCountByContactAsync(CancellationToken cancellationToken = default)
        {
            CheckDisposed();
            return DataStorage.GetUnreadMessagesCountByContactAsync(cancellationToken);
        }

        public async Task DeleteMessagesAsync(IReadOnlyList<Message> messages, CancellationToken cancellationToken)
        {
            CheckDisposed();
            var messageByFolder = messages.GroupBy(x => (x.Folder.AccountId, x.FolderId));

            foreach (var group in messageByFolder)
            {
                var message = group.First();
                var folder = message.Folder;
                var binding = new AccountFolder(folder, RunAccountServiceAsync, group.Key.AccountId);
                await binding.ExecuteAsync(service => service.DeleteMessagesAsync(folder, group.ToList(), cancellationToken), cancellationToken).ConfigureAwait(false);
            }
        }

        public async Task RestoreFromBackupIfNeededAsync(Uri downloadUri)
        {
            CheckDisposed();
            var accounts = await GetAccountsAsync(default).ConfigureAwait(true);
            var isSeedInitialized = await GetSecurityManager().IsSeedPhraseInitializedAsync().ConfigureAwait(true);
            if (accounts.Count == 0 && isSeedInitialized)
            {
                var backupFileName = GetBackupManager().GetBackupKeyFingerprint() + DataIdentificators.BackupExtension;

                using (var backup = await BackupServiceClient.DownloadAsync(downloadUri, backupFileName).ConfigureAwait(true))
                {
                    if (backup != null)
                    {
                        await GetBackupManager().RestoreBackupAsync(backup).ConfigureAwait(true);
                    }
                    else
                    {
                        // TODO: TVM-278
                        // we need to figure out what to do in case of failure to obtain or restore data from a backup.
                    }
                }
            }
        }
        public Task MarkMessagesAsReadAsync(IEnumerable<Message> messages, CancellationToken cancellationToken)
        {
            return ApplyMessageCommandAsync(messages, (accountService, m, ct) =>
            {
                return accountService.MarkMessagesAsReadAsync(m, ct);
            }, cancellationToken);
        }

        public Task MarkMessagesAsUnReadAsync(IEnumerable<Message> messages, CancellationToken cancellationToken)
        {
            return ApplyMessageCommandAsync(messages, (accountService, m, ct) =>
            {
                return accountService.MarkMessagesAsUnReadAsync(m, ct);
            }, cancellationToken);
        }

        public Task FlagMessagesAsync(IEnumerable<Message> messages, CancellationToken cancellationToken)
        {
            return ApplyMessageCommandAsync(messages, (accountService, m, ct) =>
            {
                return accountService.FlagMessagesAsync(m, ct);
            }, cancellationToken);
        }

        public Task UnflagMessagesAsync(IEnumerable<Message> messages, CancellationToken cancellationToken)
        {
            return ApplyMessageCommandAsync(messages, (accountService, m, ct) =>
            {
                return accountService.UnflagMessagesAsync(m, ct);
            }, cancellationToken);
        }

        public Task<Message> GetMessageBodyHighPriorityAsync(Message message, CancellationToken cancellationToken)
        {
            CheckDisposed();
            if (message is null)
            {
                throw new ArgumentNullException(nameof(message));
            }
            var binding = new AccountFolder(message.Folder, RunAccountServiceAsync);
            return binding.ExecuteAsync(service => service.GetMessageBodyHighPriorityAsync(message, cancellationToken), cancellationToken);
        }

        public Task<Message> GetMessageBodyAsync(Message message, CancellationToken cancellationToken)
        {
            CheckDisposed();
            if (message is null)
            {
                throw new ArgumentNullException(nameof(message));
            }
            var binding = new AccountFolder(message.Folder, RunAccountServiceAsync);
            return binding.ExecuteAsync(service => service.GetMessageBodyAsync(message, cancellationToken), cancellationToken);
        }

        public async Task SendMessageAsync(Message message, bool encrypt, bool sign, CancellationToken cancellationToken)
        {
            CheckDisposed();
            if (message is null)
            {
                throw new ArgumentNullException(nameof(message));
            }
            if (message.From.Count == 0)
            {
                throw new ArgumentException($"{nameof(message.From)} property should contain at least on address", nameof(message));
            }

            if (message.Id > 0)
            {
                if (message.Folder == null || message.Folder.AccountId <= 0 || message.Folder.Account?.Email == null)
                {
                    throw new AccountIsNotExistInDatabaseException();
                }
                var binding = new AccountFolder(message.Folder, RunAccountServiceAsync);
                await binding.ExecuteAsync(owner => SendMessageRoutesAsync(message, encrypt, sign, owner, binding.Email, cancellationToken), cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await SendMessageRoutesAsync(message, encrypt, sign, null, null, cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task SendMessageRoutesAsync(Message message, bool encrypt, bool sign,
            IAccountService draftOwner, EmailAddress ownerEmail, CancellationToken cancellationToken)
        {
            var routes = new List<(EmailAddress Email, OwnedAccountService.Operation Operation)>();
            try
            {
                foreach (var email in SplitAddress(message))
                {
                    var operation = draftOwner != null && email.Equals(ownerEmail)
                        ? null
                        : await PrepareAccountServiceOperationAsync(email, 0, cancellationToken).ConfigureAwait(false);
                    routes.Add((email, operation));
                }
                var tasks = routes.Select(route => route.Operation == null
                    ? ((AccountService)draftOwner).SendMessageTransportAsync(message, encrypt, sign, cancellationToken)
                    : route.Operation.RunAsync(service => ((AccountService)service).SendMessageTransportAsync(message, encrypt, sign, cancellationToken)));
                await Task.WhenAll(tasks).ConfigureAwait(false);
                if (routes.Count != 0 && draftOwner != null)
                {
                    await draftOwner.PermanentDeleteMessageAsync(message, CancellationToken.None).ConfigureAwait(false);
                }
            }
            finally
            {
                foreach (var route in routes)
                {
                    route.Operation?.Dispose();
                }
            }
        }

        private static IReadOnlyList<EmailAddress> SplitAddress(Message message)
        {
            var address = message.From.First();
            var res = new List<EmailAddress>();

            if (address.IsHybrid)
            {
                var decentralized = message.AllRecipients.Where(x => x.IsDecentralized).Any();
                if (decentralized)
                {
                    // if we have decentralized email recipients
                    res.Add(address);
                }

                var traditional = message.AllRecipients.Where(x => !x.IsDecentralized).Any();
                if (traditional)
                {
                    // if we have traditional email recipients
                    res.Add(address.OriginalAddress);
                }
            }
            else
            {
                res.Add(address);
            }

            return res;
        }

        public async Task<Message> CreateDraftMessageAsync(Account account, Message message, CancellationToken cancellationToken)
        {
            CheckDisposed();

            if (account is null)
            {
                throw new ArgumentNullException(nameof(account));
            }

            if (message is null)
            {
                throw new ArgumentNullException(nameof(message));
            }

            if (account.Id <= 0)
            {
                throw new AccountIsNotExistInDatabaseException();
            }
            return await RunAccountServiceAsync(account.Email, account.Id,
                service => service.CreateDraftMessageAsync(message, cancellationToken), cancellationToken).ConfigureAwait(false);
        }

        public Task<Message> UpdateDraftMessageAsync(uint id, Message message, CancellationToken cancellationToken)
        {
            CheckDisposed();
            Debug.Assert(message != null);
            Debug.Assert(message.From.Count > 0);
            var binding = new AccountFolder(message.Folder, RunAccountServiceAsync);
            return binding.ExecuteAsync(service => service.UpdateDraftMessageAsync(id, message, cancellationToken), cancellationToken);
        }

        delegate Task MessageCommandAsync(IAccountService accountService, IEnumerable<Message> messages, CancellationToken cancellationToken);
        private async Task ApplyMessageCommandAsync(IEnumerable<Message> messages, MessageCommandAsync command, CancellationToken cancellationToken)
        {
            CheckDisposed();
            foreach (var groupMessages in messages.GroupBy(message => message.Folder.AccountId))
            {
                var binding = new AccountFolder(groupMessages.First().Folder, RunAccountServiceAsync, groupMessages.Key);
                await binding.ExecuteAsync(service => command(service, groupMessages, cancellationToken), cancellationToken).ConfigureAwait(false);
            }
        }

        private Task RunAccountServiceAsync(AccountFolder binding, Func<IAccountService, Task> action, CancellationToken cancellationToken)
        {
            return RunAccountServiceAsync(binding.Email, binding.AccountId, action, cancellationToken);
        }

        private async Task RunAccountServiceAsync(EmailAddress email, int accountId, Func<IAccountService, Task> action, CancellationToken cancellationToken)
        {
            using (var operation = await PrepareAccountServiceOperationAsync(email, accountId, cancellationToken).ConfigureAwait(false))
            {
                await operation.RunAsync(action).ConfigureAwait(false);
            }
        }

        private async Task<T> RunAccountServiceAsync<T>(EmailAddress email, int accountId, Func<IAccountService, Task<T>> action, CancellationToken cancellationToken)
        {
            T result = default;
            await RunAccountServiceAsync(email, accountId, async service =>
            {
                result = await action(service).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
            return result;
        }

        private async Task<OwnedAccountService.Operation> PrepareAccountServiceOperationAsync(EmailAddress email, int accountId, CancellationToken cancellationToken)
        {
            var prepared = (OwnedAccountService)await GetAccountServiceAsync(email, accountId, cancellationToken).ConfigureAwait(false);
            return await AdmitAccountServiceAsync(email, prepared.AccountId, cancellationToken).ConfigureAwait(false);
        }

        private async Task<OwnedAccountService.Operation> AdmitAccountServiceAsync(EmailAddress email, int accountId, CancellationToken cancellationToken)
        {
            while (true)
            {
                Task change;
                lock (_lifecycleLock)
                {
                    CheckDisposed();
                    if (accountId <= 0 || email == null)
                    {
                        throw new AccountIsNotExistInDatabaseException();
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    CheckSchedulerRegistrationLocked(email);
                    change = GetIncomingSourceChangeLocked(email, accountId);
                    if (change == null && AccountServiceCache.TryGetValue(email, out var service))
                    {
                        if (service.AccountId != accountId)
                        {
                            throw new AccountIsNotExistInDatabaseException();
                        }
                        if (!service.IsClosing)
                        {
                            return service.Admit();
                        }
                    }
                }
                if (change != null)
                {
                    await WaitForCompletionAsync(change, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                await GetAccountServiceAsync(email, accountId, cancellationToken).ConfigureAwait(false);
            }
        }


        public async Task MoveMessagesAsync(IReadOnlyList<Message> messages, CompositeFolder targetFolder, CancellationToken cancellationToken)
        {
            CheckDisposed();
            var messageByFolder = messages.GroupBy(x => (x.Folder.AccountId, x.FolderId));

            foreach (var group in messageByFolder)
            {
                var message = group.First();
                var folder = message.Folder;
                var binding = new AccountFolder(folder, RunAccountServiceAsync, group.Key.AccountId);
                var target = targetFolder?.Children.FirstOrDefault(x => x.AccountId == binding.AccountId)?.Folder;
                await binding.ExecuteAsync(service => service.MoveMessagesAsync(folder, target, group.ToList(), cancellationToken), cancellationToken).ConfigureAwait(false);
            }
        }

        public IAIAgentsStorage GetAIAgentsStorage()
        {
            CheckDisposed();
            return DataStorage;
        }

        public Task UpdateMessageProcessingResultAsync(Message message, string result, CancellationToken cancellationToken = default)
        {
            CheckDisposed();
            return DataStorage.UpdateMessageProcessingResultAsync(message, result, cancellationToken);
        }

        public async Task<Folder> CreateFolderAsync(EmailAddress accountEmail, string folderName, CancellationToken cancellationToken = default)
        {
            CheckDisposed();

            if (accountEmail is null)
            {
                throw new ArgumentNullException(nameof(accountEmail));
            }

            if (string.IsNullOrWhiteSpace(folderName))
            {
                throw new ArgumentException("Folder name cannot be empty", nameof(folderName));
            }

            var newFolder = await RunAccountServiceAsync(accountEmail, 0,
                service => service.CreateFolderAsync(folderName, cancellationToken), cancellationToken).ConfigureAwait(false);

            FolderCreated?.Invoke(this, new FolderCreatedEventArgs(newFolder, accountEmail));

            return newFolder;
        }

        public async Task DeleteFolderAsync(EmailAddress accountEmail, Folder folder, CancellationToken cancellationToken = default)
        {
            CheckDisposed();

            if (accountEmail is null)
            {
                throw new ArgumentNullException(nameof(accountEmail));
            }

            if (folder is null)
            {
                throw new ArgumentNullException(nameof(folder));
            }

            int accountId = folder.AccountId;
            if (accountId <= 0)
            {
                throw new AccountIsNotExistInDatabaseException();
            }
            await RunAccountServiceAsync(accountEmail, accountId,
                service => service.DeleteFolderAsync(folder, cancellationToken), cancellationToken).ConfigureAwait(false);

            FolderDeleted?.Invoke(this, new FolderDeletedEventArgs(folder, accountEmail));
        }

        public async Task<Folder> RenameFolderAsync(EmailAddress accountEmail, Folder folder, string newName, CancellationToken cancellationToken = default)
        {
            CheckDisposed();

            if (accountEmail is null)
            {
                throw new ArgumentNullException(nameof(accountEmail));
            }

            if (folder is null)
            {
                throw new ArgumentNullException(nameof(folder));
            }

            if (string.IsNullOrWhiteSpace(newName))
            {
                throw new ArgumentException("Folder name cannot be empty", nameof(newName));
            }

            int accountId = folder.AccountId;
            if (accountId <= 0)
            {
                throw new AccountIsNotExistInDatabaseException();
            }
            var oldName = folder.FullName;
            var renamedFolder = await RunAccountServiceAsync(accountEmail, accountId,
                service => service.RenameFolderAsync(folder, newName, cancellationToken), cancellationToken).ConfigureAwait(false);

            FolderRenamed?.Invoke(this, new FolderRenamedEventArgs(renamedFolder, accountEmail, oldName));

            return renamedFolder;
        }

        public async Task<string> ClaimDecentralizedNameAsync(string name, Account account, CancellationToken cancellationToken = default)
        {
            CheckDisposed();
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("Name is empty", nameof(name));
            }

            if (account is null)
            {
                throw new ArgumentNullException(nameof(account));
            }

            var address = account.Email;
            if (address.Network != NetworkType.Eppie)
            {
                throw new NotSupportedException($"Unsupported network type: {address.Network}");
            }

            var canonicalName = NameClaim.CanonicalizeName(name);
            var publicKey = await GetSecurityManager().GetEmailPublicKeyStringAsync(address, cancellationToken).ConfigureAwait(false);
            var signature = await GetSecurityManager().SignNameClaimAsync(canonicalName, account, cancellationToken).ConfigureAwait(false);
            var response = await DecStorageClient.ClaimNameAsync(canonicalName, publicKey, signature, cancellationToken).ConfigureAwait(false);

            if (response.Equals(publicKey, StringComparison.OrdinalIgnoreCase))
            {
                return canonicalName;
            }

            return string.Empty;
        }
    }
}
