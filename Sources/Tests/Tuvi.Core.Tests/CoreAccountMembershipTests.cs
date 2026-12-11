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
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Tuvi.Core.Entities;
using Tuvi.Core.Impl;
using Tuvi.Core.Mail;
using Tuvi.Core.Tests.Infrastructure;
using TuviPgpLib.Entities;
using static Tuvi.Core.Tests.Infrastructure.CoreTestSupport;

namespace Tuvi.Core.Tests
{
    [NonParallelizable]
    public class CoreAccountMembershipTests
    {
        [TestCase(false)]
        [TestCase(true)]
        public async Task DeletionNotificationRejectsReentryAndRetainsItsOwnFailure(bool failNotification)
        {
            using var fixture = new CoreMailboxFixture();
            var account = CreateAccount();
            var failure = new IOException("AccountDeleted subscriber failed");
            int events = 0;
            fixture.Core.AccountDeleted += (_, _) =>
            {
                Interlocked.Increment(ref events);
                Assert.Throws<InvalidOperationException>(() => fixture.Core.DeleteAccountAsync(account, CancellationToken.None).GetAwaiter().GetResult());
                if (failNotification)
                {
                    throw failure;
                }
            };
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var deleting = fixture.Core.DeleteAccountAsync(account, CancellationToken.None);
            if (failNotification)
            {
                Assert.That(await Assert.ThrowsAsync<IOException>(() => deleting.WaitAsync(TestTimeout)).ConfigureAwait(false), Is.SameAs(failure));
            }
            else
            {
                await deleting.WaitAsync(TestTimeout).ConfigureAwait(false);
            }
            Assert.That(events, Is.EqualTo(1));
            Assert.That(await fixture.Native.ExistsAccountWithEmailAddressAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false), Is.False);
            fixture.Storage.Verify(x => x.DeleteAccountAsync(It.IsAny<Account>(), CancellationToken.None), Times.Once);
            fixture.Security.Verify(x => x.RemovePgpKeys(It.IsAny<Account>()), Times.Once);
        }

        [Test]
        public async Task ContactNotificationCannotJoinItsOwnDeletion()
        {
            using var fixture = new CoreMailboxFixture();
            var account = CreateAccount();
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var message = new Message
            {
                Id = 7,
                Folder = account.DefaultInboxFolder,
                Subject = "Unread contact message"
            };
            message.From.Add(new EmailAddress("sender@example.test"));
            message.To.Add(account.Email);
            await fixture.Native.AddMessageAsync(account.Email, message).WaitAsync(TestTimeout).ConfigureAwait(false);
            int notifications = 0;
            fixture.Core.ContactChanged += (_, _) =>
            {
                Assert.Throws<InvalidOperationException>(() => fixture.Core.DeleteAccountAsync(account, CancellationToken.None).WaitAsync(TestTimeout).GetAwaiter().GetResult());
                Interlocked.Increment(ref notifications);
            };
            void Forward(object sender, ContactChangedEventArgs args) => fixture.Storage.Raise(x => x.ContactChanged += null, args);
            fixture.Native.ContactChanged += Forward;
            try
            {
                await fixture.Core.DeleteAccountAsync(account, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(notifications, Is.GreaterThan(0));
                Assert.That(await fixture.Native.ExistsAccountWithEmailAddressAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false), Is.False);
            }
            finally
            {
                fixture.Native.ContactChanged -= Forward;
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task LateDeletionCannotRemoveTheReplacement(bool withoutAccountId)
        {
            using var fixture = new CoreMailboxFixture();
            var original = CreateAccount();
            var replacement = CreateAccount();
            var entered = Signal();
            var release = Signal();
            int lookups = 0;
            int reads = 0;
            fixture.Receive = (folder, _) =>
            {
                if (folder.Account.Id == replacement.Id)
                {
                    Interlocked.Increment(ref reads);
                }
                return Task.FromResult<IReadOnlyList<Message>>(Array.Empty<Message>());
            };
            await fixture.InitializeAndWaitAsync(original).ConfigureAwait(false);
            fixture.Storage.Setup(x => x.GetAccountAsync(original.Email, It.IsAny<CancellationToken>()))
                .Returns(async (EmailAddress email, CancellationToken token) =>
                {
                    var stored = await fixture.Native.GetAccountAsync(email, token).ConfigureAwait(false);
                    if (Interlocked.Increment(ref lookups) == 1)
                    {
                        entered.TrySetResult(true);
                        await release.Task.ConfigureAwait(false);
                    }
                    return stored;
                });
            Task late = fixture.Core.DeleteAccountAsync(withoutAccountId ? CreateAccount() : original, CancellationToken.None);
            try
            {
                await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                await fixture.Core.DeleteAccountAsync(original, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
                await AddReplacementAsync(fixture, replacement).ConfigureAwait(false);
                var message = await StoreControlDataAsync(fixture, replacement).ConfigureAwait(false);
                release.TrySetResult(true);
                await Assert.ThrowsAsync<AccountIsNotExistInDatabaseException>(async () => await late.WaitAsync(TestTimeout).ConfigureAwait(false)).ConfigureAwait(false);
                await AssertControlDataAsync(fixture, replacement, message).ConfigureAwait(false);
                int before = Volatile.Read(ref reads);
                await fixture.Core.CheckForNewInboxMessagesAsync().WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(Volatile.Read(ref reads), Is.EqualTo(before + 1));
                fixture.Security.Verify(x => x.RemovePgpKeys(It.IsAny<Account>()), Times.Once);
            }
            finally
            {
                release.TrySetResult(true);
                try
                {
                    await late.WaitAsync(TestTimeout).ConfigureAwait(false);
                }
                catch (AccountIsNotExistInDatabaseException)
                {
                }
            }
        }

        [TestCase(true, true)]
        [TestCase(false, true)]
        [TestCase(false, false)]
        public async Task UpdateValidatesItsRecordBeforeSqlAndBeforePublication(bool beforeSql, bool replaceTarget)
        {
            using var fixture = new CoreMailboxFixture();
            var original = CreateAccount();
            var entered = Signal();
            var release = Signal();
            int updated = 0;
            fixture.Core.AccountUpdated += (_, _) => Interlocked.Increment(ref updated);
            await fixture.InitializeAndWaitAsync(original).ConfigureAwait(false);
            var stale = await fixture.Native.GetAccountAsync(original.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            stale.AuthData = new BasicAuthData { Password = "Requested update" };
            stale.SynchronizationInterval = 1;
            fixture.Storage.Setup(x => x.UpdateAccountAuthAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()))
                .Returns(async (Account value, CancellationToken token) =>
                {
                    if (beforeSql)
                    {
                        entered.TrySetResult(true);
                        await release.Task.ConfigureAwait(false);
                    }
                    await fixture.Native.UpdateAccountAuthAsync(value, token).ConfigureAwait(false);
                    if (!beforeSql)
                    {
                        entered.TrySetResult(true);
                        await release.Task.ConfigureAwait(false);
                    }
                });
            Task update = fixture.Core.UpdateAccountAsync(stale, OAuthUpdateMode.PreserveCurrent);
            try
            {
                await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                if (replaceTarget)
                {
                    await fixture.Core.DeleteAccountAsync(original, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
                    var replacement = CreateAccount();
                    await AddReplacementAsync(fixture, replacement).ConfigureAwait(false);
                    var message = await StoreControlDataAsync(fixture, replacement).ConfigureAwait(false);
                    release.TrySetResult(true);
                    await Assert.ThrowsAsync<AccountIsNotExistInDatabaseException>(async () => await update.WaitAsync(TestTimeout).ConfigureAwait(false)).ConfigureAwait(false);
                    await AssertControlDataAsync(fixture, replacement, message).ConfigureAwait(false);
                    Assert.That(Scheduler(fixture.Core, replacement).Interval, Is.Zero);
                    Assert.That(updated, Is.Zero);
                    fixture.Security.Verify(x => x.RemovePgpKeys(It.IsAny<Account>()), Times.Once);
                }
                else
                {
                    await AddReplacementAsync(fixture, CreateAccount("other")).ConfigureAwait(false);
                    release.TrySetResult(true);
                    await update.WaitAsync(TestTimeout).ConfigureAwait(false);
                    var stored = await fixture.Native.GetAccountAsync(original.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
                    Assert.That(stored.Id, Is.EqualTo(original.Id));
                    Assert.That(((BasicAuthData)stored.AuthData).Password, Is.EqualTo("Requested update"));
                    Assert.That(updated, Is.EqualTo(1));
                    Assert.That(Scheduler(fixture.Core, original).Interval, Is.EqualTo(TimeSpan.FromMinutes(1).TotalMilliseconds));
                }
            }
            finally
            {
                release.TrySetResult(true);
                try
                {
                    await update.WaitAsync(TestTimeout).ConfigureAwait(false);
                }
                catch (AccountIsNotExistInDatabaseException) when (replaceTarget)
                {
                }
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task DeletionRejectsConflictingAdditionAndBackupBeforeSideEffects(bool backup)
        {
            using var fixture = new CoreMailboxFixture();
            var account = CreateAccount();
            account.Email = new EmailAddress("membership@eppie");
            account.Type = MailBoxType.Dec;
            var entered = Signal();
            using var release = new ManualResetEventSlim(false);
            fixture.Core.AccountDeleted += (_, _) =>
            {
                entered.TrySetResult(true);
                if (!release.Wait(TestTimeout))
                {
                    throw new TimeoutException("The deletion was not released.");
                }
            };
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            Task deletion = fixture.Core.DeleteAccountAsync(account, CancellationToken.None);
            try
            {
                await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                var candidate = CreateAccount();
                candidate.Email = account.Email;
                candidate.Type = MailBoxType.Dec;
                candidate.DecentralizedAccountIndex = (await fixture.Native.GetSettingsAsync().WaitAsync(TestTimeout).ConfigureAwait(false)).EppieAccountCounter;
                await Assert.ThrowsAsync<InvalidOperationException>(() => backup
                    ? fixture.RestoreAccountFromBackupAsync(candidate)
                    : fixture.Core.AddAccountAsync(candidate)).ConfigureAwait(false);
                fixture.Storage.Verify(x => x.ExistsAccountWithEmailAddressAsync(It.IsAny<EmailAddress>(), It.IsAny<CancellationToken>()), Times.Never);
                fixture.Storage.Verify(x => x.GetSettingsAsync(It.IsAny<CancellationToken>()), Times.Never);
                fixture.Storage.Verify(x => x.SetSettingsAsync(It.IsAny<Settings>(), It.IsAny<CancellationToken>()), Times.Never);
                fixture.Storage.Verify(x => x.AddAccountAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()), Times.Never);
                fixture.Security.Verify(x => x.CreateDefaultPgpKeysAsync(It.IsAny<Account>()), Times.Never);
                Assert.That(await fixture.Native.ExistsAccountWithEmailAddressAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false), Is.False);
                release.Set();
                await deletion.WaitAsync(TestTimeout).ConfigureAwait(false);
                fixture.ConfigureFolders();
                await (backup ? fixture.RestoreAccountFromBackupAsync(candidate) : fixture.Core.AddAccountAsync(candidate)).WaitAsync(TestTimeout).ConfigureAwait(false);
                await Scheduler(fixture.Core, candidate).GetActionTask().WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(candidate.Id, Is.Not.EqualTo(account.Id));
                Assert.That(OwnedCount(fixture.Core), Is.EqualTo(1));
                fixture.Security.Verify(x => x.CreateDefaultPgpKeysAsync(It.IsAny<Account>()), Times.Once);
            }
            finally
            {
                release.Set();
                await deletion.WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task AdditionAndBackupKeepAdmissionUntilKeysAndSchedulerAreReady(bool backup)
        {
            using var fixture = new CoreMailboxFixture();
            var account = CreateAccount();
            var entered = Signal();
            var release = Signal();
            int reads = 0;
            fixture.Receive = (_, _) =>
            {
                Interlocked.Increment(ref reads);
                return Task.FromResult<IReadOnlyList<Message>>(Array.Empty<Message>());
            };
            await fixture.InitializeAsync().ConfigureAwait(false);
            fixture.ConfigureFolders();
            fixture.Security.Setup(x => x.CreateDefaultPgpKeysAsync(It.IsAny<Account>())).Returns(async () =>
            {
                entered.TrySetResult(true);
                await release.Task.ConfigureAwait(false);
            });
            Task adding = backup ? fixture.RestoreAccountFromBackupAsync(account) : fixture.Core.AddAccountAsync(account);
            try
            {
                await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Core.DeleteAccountAsync(account, CancellationToken.None)).ConfigureAwait(false);
                fixture.Storage.Verify(x => x.GetAccountAsync(It.IsAny<EmailAddress>(), It.IsAny<CancellationToken>()), Times.Never);
                fixture.Storage.Verify(x => x.DeleteFolderAsync(It.IsAny<Account>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
                Assert.That(OwnedCount(fixture.Core), Is.Zero);
                release.TrySetResult(true);
                await adding.WaitAsync(TestTimeout).ConfigureAwait(false);
                await Scheduler(fixture.Core, account).GetActionTask().WaitAsync(TestTimeout).ConfigureAwait(false);
                int before = Volatile.Read(ref reads);
                await fixture.Core.CheckForNewInboxMessagesAsync().WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(Volatile.Read(ref reads), Is.EqualTo(before + 1));
                Assert.That(await fixture.Native.ExistsAccountWithEmailAddressAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false), Is.True);
            }
            finally
            {
                release.TrySetResult(true);
                await adding.WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        [Test]
        public async Task BackupAdmissionCoversItsExistenceDecision()
        {
            using var fixture = new CoreMailboxFixture();
            var account = CreateAccount();
            var entered = Signal();
            var release = Signal();
            await fixture.InitializeAsync(account).ConfigureAwait(false);
            var scheduler = Scheduler(fixture.Core, account);
            await scheduler.GetActionTask().WaitAsync(TestTimeout).ConfigureAwait(false);
            fixture.Storage.Setup(x => x.ExistsAccountWithEmailAddressAsync(account.Email, CancellationToken.None)).Returns(async () =>
            {
                bool exists = await fixture.Native.ExistsAccountWithEmailAddressAsync(account.Email).ConfigureAwait(false);
                entered.TrySetResult(true);
                await release.Task.ConfigureAwait(false);
                return exists;
            });
            var restored = CreateAccount();
            restored.AuthData = new BasicAuthData { Password = "Backup password" };
            Task backup = fixture.RestoreAccountFromBackupAsync(restored);
            try
            {
                await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Core.DeleteAccountAsync(account, CancellationToken.None)).ConfigureAwait(false);
                Assert.That(scheduler.IsStopping(), Is.False);
                release.TrySetResult(true);
                await backup.WaitAsync(TestTimeout).ConfigureAwait(false);
                var stored = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(stored.Id, Is.EqualTo(account.Id));
                Assert.That(((BasicAuthData)stored.AuthData).Password, Is.EqualTo("Backup password"));
                Assert.That(Scheduler(fixture.Core, account), Is.SameAs(scheduler));
                fixture.Security.Verify(x => x.CreateDefaultPgpKeysAsync(It.IsAny<Account>()), Times.Never);
            }
            finally
            {
                release.TrySetResult(true);
                await backup.WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task InitializationTransfersRecoveryAfterRemovingTheScheduler(bool failBeforeInitializationPublishes)
        {
            using var fixture = new CoreMailboxFixture();
            var account = CreateAccount();
            var control = CreateAccount("never-scheduled");
            var loading = Signal();
            var releaseLoad = Signal();
            var deleting = Signal();
            var releaseDelete = Signal();
            var failure = new IOException("Folder cleanup failed after initialization stopped the scheduler");
            int loads = 0;
            int reads = 0;
            fixture.Receive = (folder, _) =>
            {
                Assert.That(folder.Account.Id, Is.EqualTo(account.Id));
                Interlocked.Increment(ref reads);
                return Task.FromResult<IReadOnlyList<Message>>(Array.Empty<Message>());
            };
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            fixture.Storage.Setup(x => x.GetAccountsAsync(It.IsAny<CancellationToken>())).Returns(async (CancellationToken token) =>
            {
                var snapshot = await fixture.Native.GetAccountsAsync(token).ConfigureAwait(false);
                if (Interlocked.Increment(ref loads) == 1)
                {
                    loading.TrySetResult(true);
                    await releaseLoad.Task.ConfigureAwait(false);
                }
                return snapshot;
            });
            fixture.Storage.Setup(x => x.DeleteAccountAsync(It.IsAny<Account>(), CancellationToken.None))
                .Returns(async (Account value, CancellationToken token) =>
                {
                    if (value.Id == account.Id)
                    {
                        deleting.TrySetResult(true);
                        await releaseDelete.Task.ConfigureAwait(false);
                    }
                    throw failure;
                });
            Task initialization = fixture.Core.InitializeApplicationAsync("account-removal", CancellationToken.None);
            Task deletion = Task.CompletedTask;
            try
            {
                await loading.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(OwnedCount(fixture.Core), Is.Zero);
                deletion = fixture.Core.DeleteAccountAsync(account, CancellationToken.None);
                await deleting.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                if (failBeforeInitializationPublishes)
                {
                    releaseDelete.TrySetResult(true);
                    var early = await Assert.ThrowsAsync<IOException>(async () => await deletion.WaitAsync(TestTimeout).ConfigureAwait(false)).ConfigureAwait(false);
                    Assert.That(early, Is.SameAs(failure));
                }
                releaseLoad.TrySetResult(true);
                await initialization.WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(loads, Is.EqualTo(2));
                Assert.That(OwnedCount(fixture.Core), Is.EqualTo(failBeforeInitializationPublishes ? 1 : 0));
                await fixture.Native.AddAccountAsync(control).WaitAsync(TestTimeout).ConfigureAwait(false);
                var controlError = await Assert.ThrowsAsync<IOException>(() => fixture.Core.DeleteAccountAsync(control, CancellationToken.None)).ConfigureAwait(false);
                Assert.That(controlError, Is.SameAs(failure));
                Assert.That(OwnedCount(fixture.Core), Is.EqualTo(failBeforeInitializationPublishes ? 1 : 0));
                releaseDelete.TrySetResult(true);
                var actual = await Assert.ThrowsAsync<IOException>(async () => await deletion.WaitAsync(TestTimeout).ConfigureAwait(false)).ConfigureAwait(false);
                Assert.That(actual, Is.SameAs(failure));
                Assert.That(OwnedCount(fixture.Core), Is.EqualTo(1));
                await Scheduler(fixture.Core, account).GetActionTask().WaitAsync(TestTimeout).ConfigureAwait(false);
                int before = Volatile.Read(ref reads);
                await fixture.Core.CheckForNewInboxMessagesAsync().WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(Volatile.Read(ref reads), Is.EqualTo(before + 1));
                Assert.Throws<KeyNotFoundException>(() => Scheduler(fixture.Core, control));
            }
            finally
            {
                releaseLoad.TrySetResult(true);
                releaseDelete.TrySetResult(true);
                await initialization.WaitAsync(TestTimeout).ConfigureAwait(false);
                try
                {
                    await deletion.WaitAsync(TestTimeout).ConfigureAwait(false);
                }
                catch (IOException ex) when (ReferenceEquals(ex, failure))
                {
                }
            }
        }

        [Test]
        public async Task InitializationReloadsAnOutdatedAccountListWithoutRestartingSecurity()
        {
            using var fixture = new CoreMailboxFixture();
            var original = CreateAccount();
            var replacement = CreateAccount();
            var entered = Signal();
            var release = Signal();
            int loads = 0;
            var observed = new List<int>();
            fixture.Receive = (folder, _) =>
            {
                lock (observed)
                {
                    observed.Add(folder.Account.Id);
                }
                return Task.FromResult<IReadOnlyList<Message>>(Array.Empty<Message>());
            };
            await fixture.InitializeAndWaitAsync(original).ConfigureAwait(false);
            lock (observed)
            {
                observed.Clear();
            }
            fixture.Storage.Setup(x => x.GetAccountsAsync(It.IsAny<CancellationToken>())).Returns(async (CancellationToken token) =>
            {
                var snapshot = await fixture.Native.GetAccountsAsync(token).ConfigureAwait(false);
                if (Interlocked.Increment(ref loads) == 1)
                {
                    entered.TrySetResult(true);
                    await release.Task.ConfigureAwait(false);
                }
                return snapshot;
            });
            Task initialization = fixture.Core.InitializeApplicationAsync("account-removal", CancellationToken.None);
            try
            {
                await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                await fixture.Core.DeleteAccountAsync(original, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
                await AddReplacementAsync(fixture, replacement).ConfigureAwait(false);
                var message = await StoreControlDataAsync(fixture, replacement).ConfigureAwait(false);
                release.TrySetResult(true);
                await initialization.WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(loads, Is.EqualTo(2));
                Assert.That(OwnedCount(fixture.Core), Is.EqualTo(1));
                await Scheduler(fixture.Core, replacement).GetActionTask().WaitAsync(TestTimeout).ConfigureAwait(false);
                lock (observed)
                {
                    Assert.That(observed, Is.All.EqualTo(replacement.Id));
                }
                fixture.Security.Verify(x => x.StartAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
                await AssertControlDataAsync(fixture, replacement, message).ConfigureAwait(false);
            }
            finally
            {
                release.TrySetResult(true);
                await initialization.WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task StartupMailboxPreparationIsDrainedBeforeDeletionOrReset(bool reset)
        {
            var entered = Signal();
            using var release = new ManualResetEventSlim(false);
            var cancelling = Signal();
            var account = CreateAccount("preparing-startup");
            int reads = 0;
            int disposals = 0;
            var mailbox = new Mock<IMailBox>();
            mailbox.Setup(x => x.GetMessagesAsync(It.IsAny<Folder>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    Interlocked.Increment(ref reads);
                    return Task.FromResult<IReadOnlyList<Message>>(Array.Empty<Message>());
                });
            mailbox.Setup(x => x.Dispose()).Callback(() => Interlocked.Increment(ref disposals));
            using var fixture = new CoreMailboxFixture((action, interval) => new SchedulerWithTimer(async token =>
            {
                using var registration = token.Register(() => cancelling.TrySetResult(true));
                await action(token).ConfigureAwait(false);
            }, interval), mailboxFactory: _ =>
            {
                entered.TrySetResult(true);
                if (!release.Wait(TestTimeout))
                {
                    throw new TimeoutException("The startup mailbox factory was not released.");
                }
                return mailbox.Object;
            });
            await fixture.CreateStorageAsync(account).ConfigureAwait(false);
            Task<bool> initialization = fixture.Core.InitializeApplicationAsync("account-removal", CancellationToken.None);
            Task closing = Task.CompletedTask;
            try
            {
                await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(await initialization.WaitAsync(TestTimeout).ConfigureAwait(false), Is.True);
                closing = reset ? fixture.Core.ResetApplicationAsync() : fixture.Core.DeleteAccountAsync(account, CancellationToken.None);
                await cancelling.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(closing.IsCompleted, Is.False);
                Assert.That(disposals, Is.Zero);
                release.Set();
                await closing.WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(reads, Is.Zero);
                Assert.That(disposals, Is.EqualTo(1));
                Assert.That(OwnedCount(fixture.Core), Is.Zero);
                if (reset)
                {
                    Assert.That(File.Exists(fixture.FilePath), Is.False);
                }
                else
                {
                    Assert.That(await fixture.Native.ExistsAccountWithEmailAddressAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false), Is.False);
                }
            }
            finally
            {
                release.Set();
                await Task.WhenAll(initialization, closing).WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task RecoveryPublishesTheSameAccountForFolderRefreshAndPolling(bool requestServiceBeforePolling)
        {
            int created = 0;
            var entered = Signal();
            var release = Signal();
            using var fixture = new CoreMailboxFixture((action, interval) =>
            {
                int number = Interlocked.Increment(ref created);
                return new SchedulerWithTimer(async token =>
                {
                    if (number == 2)
                    {
                        entered.TrySetResult(true);
                        await release.Task.ConfigureAwait(false);
                    }
                    await action(token).ConfigureAwait(false);
                }, interval);
            });
            var account = CreateAccount();
            var failure = new IOException("Early folder failure");
            bool projects = false;
            int projectReads = 0;
            fixture.Mailbox.SetupGet(x => x.HasFolderCounters).Returns(true);
            fixture.Mailbox.Setup(x => x.GetFoldersStructureAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => projects
                ? new List<Folder> { new Folder("Inbox", FolderAttributes.Inbox), new Folder("Projects", FolderAttributes.None) }
                : new List<Folder> { new Folder("Inbox", FolderAttributes.Inbox) });
            fixture.Mailbox.Setup(x => x.GetDefaultInboxFolderAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new Folder("Inbox", FolderAttributes.Inbox));
            fixture.Receive = (folder, _) =>
            {
                if (folder.FullName == "Projects")
                {
                    Interlocked.Increment(ref projectReads);
                }
                return Task.FromResult<IReadOnlyList<Message>>(Array.Empty<Message>());
            };
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            fixture.Storage.Setup(x => x.DeleteAccountAsync(It.IsAny<Account>(), CancellationToken.None)).ThrowsAsync(failure);
            projects = true;
            try
            {
                var actual = await Assert.ThrowsAsync<IOException>(() => fixture.Core.DeleteAccountAsync(account, CancellationToken.None)).ConfigureAwait(false);
                Assert.That(actual, Is.SameAs(failure));
                await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                if (requestServiceBeforePolling)
                {
                    await fixture.Core.GetAccountServiceAsync(account.Email, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
                }
                var scheduler = Scheduler(fixture.Core, account);
                release.TrySetResult(true);
                await scheduler.GetActionTask().WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(projectReads, Is.EqualTo(1));
                await fixture.Core.CheckForNewInboxMessagesAsync().WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(projectReads, Is.EqualTo(2));
                Assert.That(OwnedCount(fixture.Core), Is.EqualTo(1));
            }
            finally
            {
                release.TrySetResult(true);
            }
        }

        private static async Task AddReplacementAsync(CoreMailboxFixture fixture, Account account)
        {
            fixture.ConfigureFolders();
            account.AuthData = new BasicAuthData { Password = "Replacement password" };
            await fixture.Core.AddAccountAsync(account).WaitAsync(TestTimeout).ConfigureAwait(false);
            await Scheduler(fixture.Core, account).GetActionTask().WaitAsync(TestTimeout).ConfigureAwait(false);
        }

        private static async Task<Message> StoreControlDataAsync(CoreMailboxFixture fixture, Account account)
        {
            var message = new Message
            {
                Id = 7,
                Folder = account.DefaultInboxFolder,
                Subject = "Replacement subject",
                TextBody = "Replacement body"
            };
            await fixture.Native.AddMessageAsync(account.Email, message).WaitAsync(TestTimeout).ConfigureAwait(false);
            fixture.Native.SavePgpPublicKeys(new PgpPublicKeyBundle { Data = new byte[] { 1, 4, 9 } });
            fixture.Native.SavePgpSecretKeys(new PgpSecretKeyBundle { Data = new byte[] { 2, 5, 8 } });
            return message;
        }

        private static async Task AssertControlDataAsync(CoreMailboxFixture fixture, Account account, Message message)
        {
            var stored = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(stored.Id, Is.EqualTo(account.Id));
            Assert.That(((BasicAuthData)stored.AuthData).Password, Is.EqualTo("Replacement password"));
            var saved = await fixture.Native.GetMessageAsync(account.Email, account.DefaultInboxFolder.FullName, message.Id).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(saved.Subject, Is.EqualTo(message.Subject));
            Assert.That(saved.TextBody, Is.EqualTo(message.TextBody));
            Assert.That((await fixture.Native.GetPgpPublicKeysAsync().WaitAsync(TestTimeout).ConfigureAwait(false)).Data, Is.EqualTo(new byte[] { 1, 4, 9 }));
            Assert.That((await fixture.Native.GetPgpSecretKeysAsync().WaitAsync(TestTimeout).ConfigureAwait(false)).Data, Is.EqualTo(new byte[] { 2, 5, 8 }));
            Assert.That(Scheduler(fixture.Core, account).IsStopping(), Is.False);
            var composites = await fixture.Core.GetCompositeAccountsAsync(CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(composites.SelectMany(x => x.Accounts).Select(x => x.Id), Is.EqualTo(new[] { account.Id }));
        }
    }
}
