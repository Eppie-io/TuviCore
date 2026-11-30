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
using static Tuvi.Core.Tests.Infrastructure.CoreTestSupport;

namespace Tuvi.Core.Tests
{
    [NonParallelizable]
    public class CoreAccountLifecycleTests
    {
        [Test]
        public async Task AdditionRegistersPollingBeforeItsWorkingMailboxIsAvailable()
        {
            var servers = new ConcurrentQueue<string>();
            var failures = new ConcurrentQueue<Exception>();
            var failure = new IOException("The working mailbox is temporarily unavailable.");
            int factories = 0;
            int temporaryDisposals = 0;
            int keysReady = 0;
            int notifications = 0;
            using var fixture = new CoreMailboxFixture(mailboxFactory: account =>
            {
                int attempt = Interlocked.Increment(ref factories);
                if (attempt == 2)
                {
                    throw failure;
                }
                var mailbox = CreateServerMailbox(account, servers);
                if (attempt == 1)
                {
                    Mock.Get(mailbox).Setup(x => x.Dispose()).Callback(() => Interlocked.Increment(ref temporaryDisposals));
                }
                return mailbox;
            });
            await fixture.InitializeAsync().ConfigureAwait(false);
            var account = CreateAccount("added-polling");
            account.IncomingServerAddress = "added.example.test";
            fixture.Security.Setup(x => x.CreateDefaultPgpKeysAsync(It.IsAny<Account>()))
                .Callback(() => Interlocked.Exchange(ref keysReady, 1)).Returns(Task.CompletedTask);
            fixture.Core.ExceptionOccurred += (_, args) => failures.Enqueue(args.Exception);
            fixture.Core.AccountAdded += (_, args) =>
            {
                Assert.That(args.Account.Id, Is.EqualTo(account.Id));
                Assert.That(keysReady, Is.EqualTo(1));
                Assert.That(temporaryDisposals, Is.EqualTo(1));
                Assert.That(Scheduler(fixture.Core, account), Is.Not.Null);
                Interlocked.Increment(ref notifications);
            };

            await fixture.Core.AddAccountAsync(account).WaitAsync(TestTimeout).ConfigureAwait(false);

            var saved = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(saved.Id, Is.EqualTo(account.Id).And.Positive);
            Assert.That(saved.IncomingServerAddress, Is.EqualTo(account.IncomingServerAddress));
            Assert.That(notifications, Is.EqualTo(1));
            await Scheduler(fixture.Core, account).GetActionTask().WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(failures.ToArray(), Is.EqualTo(new[] { failure }));
            Assert.That(servers, Is.Empty);
            await fixture.Core.CheckForNewInboxMessagesAsync().WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(servers.ToArray(), Is.EqualTo(new[] { account.IncomingServerAddress }));
            Assert.That(failures.ToArray(), Is.EqualTo(new[] { failure }));
            fixture.Security.Verify(x => x.CreateDefaultPgpKeysAsync(It.Is<Account>(value => value.Id == account.Id)), Times.Once);
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task ShutdownWaitsForAccountAdditionResources(bool reset, bool holdKeys)
        {
            using var fixture = new CoreMailboxFixture();
            await fixture.InitializeAsync().ConfigureAwait(false);
            var account = CreateAccount("shutdown-addition");
            var inbox = new Folder("Inbox", FolderAttributes.Inbox) { Account = account };
            var entered = Signal();
            var release = Signal();
            var order = new ConcurrentQueue<string>();
            int temporaryDisposals = 0;
            int resourcesClosed = 0;
            int lateAccesses = 0;
            int notifications = 0;
            fixture.Core.AccountAdded += (_, _) => Interlocked.Increment(ref notifications);
            fixture.Mailbox.Setup(x => x.Dispose()).Callback(() =>
            {
                if (Volatile.Read(ref resourcesClosed) != 0)
                {
                    Interlocked.Increment(ref lateAccesses);
                }
                Interlocked.Increment(ref temporaryDisposals);
                order.Enqueue("mailbox");
            });
            fixture.Mailbox.Setup(x => x.GetFoldersStructureAsync(It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    if (!holdKeys)
                    {
                        entered.TrySetResult(true);
                        await release.Task.ConfigureAwait(false);
                    }
                    if (Volatile.Read(ref resourcesClosed) != 0)
                    {
                        Interlocked.Increment(ref lateAccesses);
                    }
                    await fixture.Native.GetAccountsAsync().ConfigureAwait(false);
                    order.Enqueue("folders");
                    return (IList<Folder>)new List<Folder> { inbox };
                });
            fixture.Mailbox.Setup(x => x.GetDefaultInboxFolderAsync(It.IsAny<CancellationToken>())).ReturnsAsync(inbox);
            fixture.Storage.Setup(x => x.AddAccountAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()))
                .Returns(async (Account value, CancellationToken token) =>
                {
                    await fixture.Native.AddAccountAsync(value, token).ConfigureAwait(false);
                    order.Enqueue("write");
                });
            fixture.Security.Setup(x => x.CreateDefaultPgpKeysAsync(It.IsAny<Account>()))
                .Returns(async (Account value) =>
                {
                    if (holdKeys)
                    {
                        entered.TrySetResult(true);
                        await release.Task.ConfigureAwait(false);
                    }
                    if (Volatile.Read(ref resourcesClosed) != 0)
                    {
                        Interlocked.Increment(ref lateAccesses);
                    }
                    await fixture.Native.GetAccountAsync(value.Email).ConfigureAwait(false);
                    order.Enqueue("keys");
                });
            fixture.Storage.Setup(x => x.Dispose()).Callback(() =>
            {
                Volatile.Write(ref resourcesClosed, 1);
                order.Enqueue("storage");
                fixture.Native.Dispose();
            });
            fixture.Security.Setup(x => x.ResetAsync()).Returns(async () =>
            {
                Volatile.Write(ref resourcesClosed, 1);
                order.Enqueue("reset");
                await fixture.Native.ResetAsync().ConfigureAwait(false);
            });
            Task adding = fixture.Core.AddAccountAsync(account);
            Task shutdown = Task.CompletedTask;
            try
            {
                await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(await fixture.Native.ExistsAccountWithEmailAddressAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false), Is.EqualTo(holdKeys));
                Assert.That(temporaryDisposals, Is.EqualTo(holdKeys ? 1 : 0));
                shutdown = reset ? fixture.Core.ResetApplicationAsync() : fixture.Core.BeginDispose();
                Assert.That(shutdown.IsCompleted, Is.False);
                fixture.Storage.Verify(x => x.Dispose(), Times.Never);
                fixture.Security.Verify(x => x.ResetAsync(), Times.Never);
                release.TrySetResult(true);
                await Assert.ThrowsAsync<ObjectDisposedException>(() => adding.WaitAsync(TestTimeout)).ConfigureAwait(false);
                await shutdown.WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(temporaryDisposals, Is.EqualTo(1));
                Assert.That(lateAccesses, Is.Zero);
                Assert.That(notifications, Is.Zero);
                Assert.That(OwnedCount(fixture.Core), Is.Zero);
                if (holdKeys)
                {
                    Assert.That(order.Take(4), Is.EqualTo(new[] { "folders", "mailbox", "write", "keys" }));
                }
                else
                {
                    fixture.Storage.Verify(x => x.AddAccountAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()), Times.Never);
                    fixture.Security.Verify(x => x.CreateDefaultPgpKeysAsync(It.IsAny<Account>()), Times.Never);
                    Assert.That(order.Take(2), Is.EqualTo(new[] { "folders", "mailbox" }));
                }
                Assert.That(order.Last(), Is.EqualTo(reset ? "reset" : "storage"));
                fixture.Core.Dispose();
                fixture.Storage.Verify(x => x.Dispose(), Times.Once);
                fixture.Security.Verify(x => x.ResetAsync(), reset ? Times.Once() : Times.Never());
            }
            finally
            {
                release.TrySetResult(true);
                try
                {
                    await adding.WaitAsync(TestTimeout).ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                }
                await shutdown.WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task AdditionFactoryCannotJoinItsOwnShutdown(bool reset)
        {
            Action rejectShutdown = null;
            Func<Task> addNested = null;
            var account = CreateAccount("addition-reentry");
            var nested = CreateAccount("addition-reentry-nested");
            int parentFactories = 0;
            var servers = new ConcurrentQueue<string>();
            using var fixture = new CoreMailboxFixture(mailboxFactory: value =>
            {
                rejectShutdown();
                if (value.Email.Equals(account.Email) && Interlocked.Increment(ref parentFactories) == 1)
                {
                    addNested().WaitAsync(TestTimeout).GetAwaiter().GetResult();
                }
                return CreateServerMailbox(value, servers);
            });
            await fixture.InitializeAsync().ConfigureAwait(false);
            int attempts = 0;
            rejectShutdown = () =>
            {
                Assert.Throws<InvalidOperationException>(() =>
                {
                    if (reset)
                    {
                        fixture.Core.ResetApplicationAsync();
                    }
                    else
                    {
                        fixture.Core.BeginDispose();
                    }
                });
                Interlocked.Increment(ref attempts);
            };
            addNested = () => fixture.Core.AddAccountAsync(nested);
            fixture.Core.AccountAdded += (_, args) =>
            {
                if (args.Account.Email.Equals(nested.Email))
                {
                    rejectShutdown();
                }
            };
            await fixture.Core.AddAccountAsync(account).WaitAsync(TestTimeout).ConfigureAwait(false);
            await Task.WhenAll(Scheduler(fixture.Core, account).GetActionTask(), Scheduler(fixture.Core, nested).GetActionTask()).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(attempts, Is.GreaterThanOrEqualTo(5));
            fixture.Storage.Verify(x => x.Dispose(), Times.Never);
            fixture.Security.Verify(x => x.ResetAsync(), Times.Never);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task AdditionObservesCancellationOnlyUntilStorageWriteCompletes(bool cancelAfterCommit)
        {
            using var cancellation = new CancellationTokenSource();
            var servers = new ConcurrentQueue<string>();
            using var fixture = new CoreMailboxFixture(mailboxFactory: account => CreateServerMailbox(account, servers));
            await fixture.InitializeAsync().ConfigureAwait(false);
            var account = CreateAccount("addition-cancellation");
            account.IncomingServerAddress = "added.example.test";
            bool keysReady = false;
            int added = 0;
            fixture.Security.Setup(x => x.CreateDefaultPgpKeysAsync(It.IsAny<Account>())).Returns(() =>
            {
                keysReady = true;
                return Task.CompletedTask;
            });
            fixture.Core.AccountAdded += (_, args) =>
            {
                ++added;
                Assert.That(keysReady, Is.True);
                Assert.That(args.Account.Id, Is.EqualTo(account.Id));
                Assert.That(Scheduler(fixture.Core, args.Account).IsStopping(), Is.False);
            };
            fixture.Storage.Setup(x => x.AddAccountAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()))
                .Returns(async (Account value, CancellationToken token) =>
                {
                    Assert.That(token, Is.EqualTo(cancellation.Token));
                    if (!cancelAfterCommit)
                    {
                        cancellation.Cancel();
                    }
                    await fixture.Native.AddAccountAsync(value, token).ConfigureAwait(false);
                    if (cancelAfterCommit)
                    {
                        cancellation.Cancel();
                    }
                });

            if (cancelAfterCommit)
            {
                await fixture.Core.AddAccountAsync(account, cancellation.Token).WaitAsync(TestTimeout).ConfigureAwait(false);
                var saved = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(saved.Id, Is.EqualTo(account.Id));
                Assert.That(saved.IncomingServerAddress, Is.EqualTo("added.example.test"));
                Assert.That(added, Is.EqualTo(1));
                fixture.Security.Verify(x => x.CreateDefaultPgpKeysAsync(It.Is<Account>(value => value.Id == account.Id)), Times.Once);
                var scheduler = Scheduler(fixture.Core, account);
                await scheduler.GetActionTask().WaitAsync(TestTimeout).ConfigureAwait(false);
                int before = servers.Count;
                await fixture.Core.CheckForNewInboxMessagesAsync().WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(servers.Skip(before), Is.EqualTo(new[] { "added.example.test" }));
            }
            else
            {
                await Assert.CatchAsync<OperationCanceledException>(() => fixture.Core.AddAccountAsync(account, cancellation.Token).WaitAsync(TestTimeout)).ConfigureAwait(false);
                Assert.That(await fixture.Native.ExistsAccountWithEmailAddressAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false), Is.False);
                Assert.That(added, Is.Zero);
                Assert.That(OwnedCount(fixture.Core), Is.Zero);
                Assert.Throws<KeyNotFoundException>(() => Scheduler(fixture.Core, account));
                fixture.Security.Verify(x => x.CreateDefaultPgpKeysAsync(It.IsAny<Account>()), Times.Never);
            }
            Assert.That(cancellation.IsCancellationRequested, Is.True);
            fixture.Storage.Verify(x => x.AddAccountAsync(It.IsAny<Account>(), cancellation.Token), Times.Once);
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public async Task UpdateObservesCancellationOnlyUntilStorageWriteCompletes(bool cancelAfterCommit, bool changeAuthorization)
        {
            using var cancellation = new CancellationTokenSource();
            var servers = new ConcurrentQueue<string>();
            using var fixture = new CoreMailboxFixture(mailboxFactory: account => CreateServerMailbox(account, servers));
            var account = CreateAccount("update-cancellation");
            account.IncomingServerAddress = "original.example.test";
            account.AuthData = new BasicAuthData { Password = "original-password" };
            await fixture.InitializeAsync(account).ConfigureAwait(false);
            var scheduler = Scheduler(fixture.Core, account);
            await scheduler.GetActionTask().WaitAsync(TestTimeout).ConfigureAwait(false);
            double originalInterval = scheduler.Interval;
            int updated = 0;
            fixture.Core.AccountUpdated += (_, args) =>
            {
                ++updated;
                Assert.That(args.Account.IncomingServerAddress, Is.EqualTo("updated.example.test"));
                Assert.That(Scheduler(fixture.Core, args.Account).Interval, Is.EqualTo(TimeSpan.FromMinutes(20).TotalMilliseconds));
            };
            var edited = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            edited.IncomingServerAddress = "updated.example.test";
            edited.SynchronizationInterval = 20;
            if (changeAuthorization)
            {
                edited.AuthData = new BasicAuthData { Password = "updated-password" };
            }
            async Task WriteAsync(Account value, CancellationToken token)
            {
                Assert.That(token, Is.EqualTo(cancellation.Token));
                if (!cancelAfterCommit)
                {
                    cancellation.Cancel();
                }
                if (changeAuthorization)
                {
                    await fixture.Native.UpdateAccountAuthAsync(value, token).ConfigureAwait(false);
                }
                else
                {
                    await fixture.Native.UpdateAccountAsync(value, token).ConfigureAwait(false);
                }
                if (cancelAfterCommit)
                {
                    cancellation.Cancel();
                }
            }
            if (changeAuthorization)
            {
                fixture.Storage.Setup(x => x.UpdateAccountAuthAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>())).Returns(WriteAsync);
            }
            else
            {
                fixture.Storage.Setup(x => x.UpdateAccountAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>())).Returns(WriteAsync);
            }

            if (cancelAfterCommit)
            {
                await fixture.Core.UpdateAccountAsync(edited, OAuthUpdateMode.PreserveCurrent, cancellation.Token).WaitAsync(TestTimeout).ConfigureAwait(false);
            }
            else
            {
                await Assert.CatchAsync<OperationCanceledException>(() => fixture.Core.UpdateAccountAsync(edited, OAuthUpdateMode.PreserveCurrent, cancellation.Token).WaitAsync(TestTimeout)).ConfigureAwait(false);
            }
            Assert.That(cancellation.IsCancellationRequested, Is.True);
            string expectedServer = cancelAfterCommit ? "updated.example.test" : "original.example.test";
            var saved = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            var cached = (await fixture.Core.GetCompositeAccountsAsync(CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false)).Single().Accounts.Single();
            Assert.That(saved.IncomingServerAddress, Is.EqualTo(expectedServer));
            Assert.That(cached.IncomingServerAddress, Is.EqualTo(expectedServer));
            Assert.That(saved.SynchronizationInterval, Is.EqualTo(cancelAfterCommit ? 20 : 0));
            Assert.That(cached.SynchronizationInterval, Is.EqualTo(saved.SynchronizationInterval));
            Assert.That(((BasicAuthData)saved.AuthData).Password, Is.EqualTo(cancelAfterCommit && changeAuthorization ? "updated-password" : "original-password"));
            Assert.That(scheduler.Interval, Is.EqualTo(cancelAfterCommit ? TimeSpan.FromMinutes(20).TotalMilliseconds : originalInterval));
            Assert.That(updated, Is.EqualTo(cancelAfterCommit ? 1 : 0));
            await scheduler.GetActionTask().WaitAsync(TestTimeout).ConfigureAwait(false);
            int before = servers.Count;
            await fixture.Core.CheckForNewInboxMessagesAsync().WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(servers.Skip(before), Is.EqualTo(new[] { expectedServer }));
            fixture.Storage.Verify(x => x.UpdateAccountAsync(It.IsAny<Account>(), cancellation.Token), changeAuthorization ? Times.Never() : Times.Once());
            fixture.Storage.Verify(x => x.UpdateAccountAuthAsync(It.IsAny<Account>(), cancellation.Token), changeAuthorization ? Times.Once() : Times.Never());
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task SaltedPasswordUpdateIsPersistedAndUsedToPrepareMailbox(bool restore)
        {
            var preparedPasswords = new List<string>();
            var mailbox = new Mock<IMailBox>();
            mailbox.Setup(x => x.GetMessagesAsync(It.IsAny<Folder>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(System.Array.Empty<Message>());
            mailbox.Setup(x => x.GetLaterMessagesAsync(It.IsAny<Folder>(), It.IsAny<int>(), It.IsAny<Message>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(System.Array.Empty<Message>());
            using var fixture = new CoreMailboxFixture(mailboxFactory: account =>
            {
                preparedPasswords.Add(((ProtonAuthData)account.AuthData).SaltedPassword);
                return mailbox.Object;
            });
            var account = CreateAccount("proton-password");
            account.Type = MailBoxType.Proton;
            account.AuthData = new ProtonAuthData
            {
                UserId = "same-user",
                RefreshToken = "same-refresh",
                SaltedPassword = "before-password"
            };
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var edited = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            ((ProtonAuthData)edited.AuthData).SaltedPassword = "after-password";
            if (restore)
            {
                await fixture.RestoreAccountFromBackupAsync(edited).WaitAsync(TestTimeout).ConfigureAwait(false);
            }
            else
            {
                await fixture.Core.UpdateAccountAsync(edited, OAuthUpdateMode.PreserveCurrent).WaitAsync(TestTimeout).ConfigureAwait(false);
            }
            var saved = (ProtonAuthData)(await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false)).AuthData;
            Assert.That(saved.UserId, Is.EqualTo("same-user"));
            Assert.That(saved.RefreshToken, Is.EqualTo("same-refresh"));
            Assert.That(saved.SaltedPassword, Is.EqualTo("after-password"));
            Assert.That(preparedPasswords, Is.EqualTo(new[] { "before-password", "after-password" }));
        }

        [Test]
        public async Task UpdateIsRejectedWhileDeletionOwnsTheAccount()
        {
            using var fixture = new CoreMailboxFixture();
            var account = CreateAccount();
            var entered = Signal();
            var release = Signal();
            int updated = 0;
            int reads = 0;
            fixture.Receive = (_, _) =>
            {
                Interlocked.Increment(ref reads);
                return Task.FromResult<IReadOnlyList<Message>>(Array.Empty<Message>());
            };
            fixture.Core.AccountUpdated += (_, _) => Interlocked.Increment(ref updated);
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var update = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            update.SynchronizationInterval = 20;
            fixture.Storage.Setup(x => x.DeleteAccountAsync(It.IsAny<Account>(), CancellationToken.None))
                .Returns(async (Account value, CancellationToken token) =>
                {
                    entered.TrySetResult(true);
                    await release.Task.ConfigureAwait(false);
                    await fixture.Native.DeleteAccountAsync(value, token).ConfigureAwait(false);
                });
            Task deleting = fixture.Core.DeleteAccountAsync(account, CancellationToken.None);
            try
            {
                await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Core.UpdateAccountAsync(update, OAuthUpdateMode.PreserveCurrent)).ConfigureAwait(false);
                fixture.Storage.Verify(x => x.UpdateAccountAuthAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()), Times.Never);
                Assert.That(updated, Is.Zero);
                release.TrySetResult(true);
                await deleting.WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(OwnedCount(fixture.Core), Is.Zero);
                int before = Volatile.Read(ref reads);
                await fixture.Core.CheckForNewInboxMessagesAsync().WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(Volatile.Read(ref reads), Is.EqualTo(before));
            }
            finally
            {
                release.TrySetResult(true);
                await deleting.WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        public async Task AdditionIsReadyBeforeItsNotification(int operation)
        {
            int temporaryDisposals = 0;
            int mailboxes = 0;
            var servers = new ConcurrentQueue<string>();
            using var fixture = new CoreMailboxFixture(mailboxFactory: operation == 3 ? account =>
            {
                var mailbox = CreateServerMailbox(account, servers);
                if (Interlocked.Increment(ref mailboxes) == 1)
                {
                    Mock.Get(mailbox).Setup(x => x.Dispose()).Callback(() => Interlocked.Increment(ref temporaryDisposals));
                }
                return mailbox;
            }
            : null);
            var account = CreateAccount();
            var entered = Signal();
            using var release = new ManualResetEventSlim(false);
            int reads = 0;
            fixture.Receive = (_, _) =>
            {
                Interlocked.Increment(ref reads);
                return Task.FromResult<IReadOnlyList<Message>>(Array.Empty<Message>());
            };
            void HoldNotification(object sender, AccountEventArgs args)
            {
                try
                {
                    if (operation == 3)
                    {
                        Assert.That(temporaryDisposals, Is.EqualTo(1));
                        Assert.That(OwnedCount(fixture.Core), Is.EqualTo(1));
                        Assert.That(Scheduler(fixture.Core, args.Account), Is.Not.Null);
                        fixture.Core.Dispose();
                    }
                }
                finally
                {
                    entered.TrySetResult(true);
                }
                if (!release.Wait(TestTimeout))
                {
                    throw new TimeoutException("The account notification was not released.");
                }
            }
            if (operation == 2)
            {
                await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
                fixture.Core.AccountUpdated += HoldNotification;
            }
            else
            {
                await fixture.InitializeAsync().ConfigureAwait(false);
                fixture.Core.AccountAdded += HoldNotification;
            }
            ConfigureFolders(fixture);
            Task adding = Task.Run(() => operation == 0 || operation == 3 ? fixture.Core.AddAccountAsync(account) : fixture.RestoreAccountFromBackupAsync(account));
            try
            {
                await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                if (operation == 3)
                {
                    release.Set();
                    await adding.WaitAsync(TestTimeout).ConfigureAwait(false);
                    fixture.Storage.Verify(x => x.Dispose(), Times.Once);
                    Assert.That(OwnedCount(fixture.Core), Is.Zero);
                    return;
                }
                await fixture.Core.InitializeApplicationAsync("account-removal", CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
                release.Set();
                await adding.WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That((await fixture.Native.GetAccountsAsync().WaitAsync(TestTimeout).ConfigureAwait(false)).Count, Is.EqualTo(1));
                Assert.That(OwnedCount(fixture.Core), Is.EqualTo(1));
                await Scheduler(fixture.Core, account).GetActionTask().WaitAsync(TestTimeout).ConfigureAwait(false);
                int before = Volatile.Read(ref reads);
                await fixture.Core.CheckForNewInboxMessagesAsync().WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(Volatile.Read(ref reads), Is.EqualTo(before + 1));
            }
            finally
            {
                release.Set();
                await adding.WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        [Test]
        public async Task NestedDeletionCannotJoinAnActiveAncestor()
        {
            using var fixture = new CoreMailboxFixture();
            var first = CreateAccount("first");
            var second = CreateAccount("second");
            await fixture.InitializeAsync(first, second).ConfigureAwait(false);
            await Task.WhenAll(Scheduler(fixture.Core, first).GetActionTask(), Scheduler(fixture.Core, second).GetActionTask()).WaitAsync(TestTimeout).ConfigureAwait(false);
            Task inner = Task.CompletedTask;
            bool rejected = false;
            int events = 0;
            fixture.Core.AccountDeleted += (_, args) =>
            {
                Interlocked.Increment(ref events);
                if (args.Account.Id == first.Id)
                {
                    fixture.Core.DeleteAccountAsync(second, CancellationToken.None).WaitAsync(TestTimeout).GetAwaiter().GetResult();
                }
                else
                {
                    inner = fixture.Core.DeleteAccountAsync(first, CancellationToken.None);
                    if (inner.IsCompleted)
                    {
                        Assert.Throws<InvalidOperationException>(() => inner.GetAwaiter().GetResult());
                        rejected = true;
                    }
                }
            };
            await fixture.Core.DeleteAccountAsync(first, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
            if (!rejected)
            {
                await inner.WaitAsync(TestTimeout).ConfigureAwait(false);
            }
            Assert.That(rejected, Is.True, "The last A -> B -> A call must be rejected while B's notification is active.");
            Assert.That(events, Is.EqualTo(2));
            Assert.That(await fixture.Native.GetAccountsAsync().WaitAsync(TestTimeout).ConfigureAwait(false), Is.Empty);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ReinitializationReusesAndEventuallyClosesOneMailbox(bool reset)
        {
            int created = 0;
            int disposed = 0;
            int reads = 0;
            using var fixture = new CoreMailboxFixture(mailboxFactory: _ =>
            {
                Interlocked.Increment(ref created);
                var mailbox = new Mock<IMailBox>();
                mailbox.Setup(x => x.GetMessagesAsync(It.IsAny<Folder>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                    .Returns(() =>
                    {
                        Interlocked.Increment(ref reads);
                        return Task.FromResult<IReadOnlyList<Message>>(Array.Empty<Message>());
                    });
                mailbox.Setup(x => x.Dispose()).Callback(() => Interlocked.Increment(ref disposed));
                return mailbox.Object;
            });
            var account = CreateAccount();
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var folder = (await fixture.Core.GetCompositeAccountsAsync(CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false)).Single().DefaultInboxFolder;
            for (int i = 0; i < 2; ++i)
            {
                await fixture.Core.InitializeApplicationAsync("account-removal", CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
                await Scheduler(fixture.Core, account).GetActionTask().WaitAsync(TestTimeout).ConfigureAwait(false);
            }
            int before = Volatile.Read(ref reads);
            await folder.ReceiveNewMessagesAsync().WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(folder.Exceptions, Is.Empty);
            Assert.That(Volatile.Read(ref reads), Is.GreaterThan(before));
            Assert.That(created, Is.EqualTo(1));
            Assert.That(disposed, Is.Zero);
            if (reset)
            {
                await fixture.Core.ResetApplicationAsync().WaitAsync(TestTimeout).ConfigureAwait(false);
            }
            fixture.Core.Dispose();
            fixture.Core.Dispose();
            Assert.That(disposed, Is.EqualTo(1));
        }

        [Test]
        public async Task UpdateStartedBeforeDeletionIsRejectedBeforePublication()
        {
            using var fixture = new CoreMailboxFixture();
            var account = CreateAccount();
            var sqlCompleted = Signal();
            var releaseUpdate = Signal();
            var folderEntered = Signal();
            var releaseDeletion = Signal();
            int notifications = 0;
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            fixture.Core.AccountUpdated += (_, _) => Interlocked.Increment(ref notifications);
            fixture.Storage.Setup(x => x.UpdateAccountAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()))
                .Returns(async (Account value, CancellationToken token) =>
                {
                    await fixture.Native.UpdateAccountAsync(value, token).ConfigureAwait(false);
                    sqlCompleted.TrySetResult(true);
                    await releaseUpdate.Task.ConfigureAwait(false);
                });
            fixture.Storage.Setup(x => x.DeleteAccountAsync(It.IsAny<Account>(), CancellationToken.None))
                .Returns(async (Account value, CancellationToken token) =>
                {
                    folderEntered.TrySetResult(true);
                    await releaseDeletion.Task.ConfigureAwait(false);
                    await fixture.Native.DeleteAccountAsync(value, token).ConfigureAwait(false);
                });
            var changed = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            changed.SynchronizationInterval = 20;
            Task update = fixture.Core.UpdateAccountAsync(changed, OAuthUpdateMode.PreserveCurrent);
            Task deletion = Task.CompletedTask;
            try
            {
                await sqlCompleted.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                deletion = fixture.Core.DeleteAccountAsync(account, CancellationToken.None);
                await folderEntered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                releaseUpdate.TrySetResult(true);
                await Assert.ThrowsAsync<InvalidOperationException>(async () => await update.WaitAsync(TestTimeout).ConfigureAwait(false)).ConfigureAwait(false);
                Assert.That(notifications, Is.Zero);
                releaseDeletion.TrySetResult(true);
                await deletion.WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(OwnedCount(fixture.Core), Is.Zero);
            }
            finally
            {
                releaseUpdate.TrySetResult(true);
                releaseDeletion.TrySetResult(true);
                try
                {
                    await update.WaitAsync(TestTimeout).ConfigureAwait(false);
                }
                catch (InvalidOperationException)
                {
                }
                await deletion.WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        [Test]
        public async Task CompletedAdditionCannotReleaseTheNextAdditionsAdmission()
        {
            using var fixture = new CoreMailboxFixture();
            var first = CreateAccount();
            var second = CreateAccount();
            var keysEntered = Signal();
            var releaseKeys = Signal();
            int keys = 0;
            int notifications = 0;
            Task secondAddition = Task.CompletedTask;
            await fixture.InitializeAsync().ConfigureAwait(false);
            ConfigureFolders(fixture);
            fixture.Security.Setup(x => x.CreateDefaultPgpKeysAsync(It.IsAny<Account>())).Returns(async () =>
            {
                if (Interlocked.Increment(ref keys) != 2)
                {
                    return;
                }
                keysEntered.TrySetResult(true);
                await releaseKeys.Task.ConfigureAwait(false);
            });
            fixture.Core.AccountAdded += (_, args) =>
            {
                if (Interlocked.Increment(ref notifications) != 1)
                {
                    return;
                }
                fixture.Core.DeleteAccountAsync(args.Account, CancellationToken.None).WaitAsync(TestTimeout).GetAwaiter().GetResult();
                secondAddition = fixture.Core.AddAccountAsync(second);
            };
            try
            {
                await fixture.Core.AddAccountAsync(first).WaitAsync(TestTimeout).ConfigureAwait(false);
                await keysEntered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Core.DeleteAccountAsync(second, CancellationToken.None)).ConfigureAwait(false);
                releaseKeys.TrySetResult(true);
                await secondAddition.WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(notifications, Is.EqualTo(2));
                Assert.That(OwnedCount(fixture.Core), Is.EqualTo(1));
                Assert.That((await fixture.Native.GetAccountAsync(second.Email).WaitAsync(TestTimeout).ConfigureAwait(false)).Id, Is.EqualTo(second.Id));
            }
            finally
            {
                releaseKeys.TrySetResult(true);
                await secondAddition.WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        [Test]
        public async Task InheritedCompletedDeletionContextCanStartAnotherDeletion()
        {
            using var fixture = new CoreMailboxFixture();
            var first = CreateAccount("first");
            var second = CreateAccount("second");
            var start = Signal();
            var entered = Signal();
            var release = Signal();
            Task inherited = Task.CompletedTask;
            await fixture.InitializeAsync(first, second).ConfigureAwait(false);
            await Task.WhenAll(Scheduler(fixture.Core, first).GetActionTask(), Scheduler(fixture.Core, second).GetActionTask()).WaitAsync(TestTimeout).ConfigureAwait(false);
            fixture.Core.AccountDeleted += (_, args) =>
            {
                if (args.Account.Id != first.Id)
                {
                    return;
                }
                inherited = Task.Run(async () =>
                {
                    await start.Task.ConfigureAwait(false);
                    await fixture.Core.DeleteAccountAsync(second, CancellationToken.None).ConfigureAwait(false);
                });
            };
            await fixture.Core.DeleteAccountAsync(first, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
            fixture.Storage.Setup(x => x.DeleteAccountAsync(It.Is<Account>(value => value.Id == second.Id), CancellationToken.None))
                .Returns(async (Account value, CancellationToken token) =>
                {
                    entered.TrySetResult(true);
                    await release.Task.ConfigureAwait(false);
                    await fixture.Native.DeleteAccountAsync(value, token).ConfigureAwait(false);
                });
            try
            {
                start.TrySetResult(true);
                await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(inherited.IsCompleted, Is.False);
                release.TrySetResult(true);
                await inherited.WaitAsync(TestTimeout).ConfigureAwait(false);
                fixture.Storage.Verify(x => x.DeleteAccountAsync(It.Is<Account>(value => value.Id == second.Id), CancellationToken.None), Times.Once);
                Assert.That(await fixture.Native.ExistsAccountWithEmailAddressAsync(second.Email).WaitAsync(TestTimeout).ConfigureAwait(false), Is.False);
            }
            finally
            {
                start.TrySetResult(true);
                release.TrySetResult(true);
                await inherited.WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        [Test]
        public async Task ReplacementClosesOldMailboxAfterItsActiveServiceCall()
        {
            int created = 0;
            int oldDisposed = 0;
            int newDisposed = 0;
            int newReads = 0;
            bool hold = false;
            var entered = Signal();
            var release = Signal();
            var closed = Signal();
            using var fixture = new CoreMailboxFixture(mailboxFactory: _ =>
            {
                bool first = Interlocked.Increment(ref created) == 1;
                var mailbox = new Mock<IMailBox>();
                mailbox.Setup(x => x.GetMessagesAsync(It.IsAny<Folder>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                    .Returns(async () =>
                    {
                        if (first && Volatile.Read(ref hold))
                        {
                            entered.TrySetResult(true);
                            await release.Task.ConfigureAwait(false);
                            Assert.That(Volatile.Read(ref oldDisposed), Is.Zero);
                        }
                        if (!first)
                        {
                            Interlocked.Increment(ref newReads);
                        }
                        return (IReadOnlyList<Message>)Array.Empty<Message>();
                    });
                mailbox.Setup(x => x.Dispose()).Callback(() =>
                {
                    if (first)
                    {
                        Interlocked.Increment(ref oldDisposed);
                        closed.TrySetResult(true);
                    }
                    else
                    {
                        Interlocked.Increment(ref newDisposed);
                    }
                });
                return mailbox.Object;
            });
            var account = CreateAccount();
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var oldService = await fixture.Core.GetAccountServiceAsync(account.Email, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
            Volatile.Write(ref hold, true);
            Task receiving = oldService.ReceiveNewMessagesInFolderAsync(account.DefaultInboxFolder);
            try
            {
                await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                var changed = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
                changed.OutgoingServerAddress = "new.example.test";
                await fixture.Core.UpdateAccountAsync(changed, OAuthUpdateMode.PreserveCurrent).WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(created, Is.EqualTo(2));
                Assert.That(oldDisposed, Is.Zero);
                await Assert.ThrowsAsync<ObjectDisposedException>(() => oldService.ReceiveNewMessagesInFolderAsync(account.DefaultInboxFolder)).ConfigureAwait(false);
                release.TrySetResult(true);
                await receiving.WaitAsync(TestTimeout).ConfigureAwait(false);
                await closed.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                var current = await fixture.Core.GetAccountServiceAsync(account.Email, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
                await current.ReceiveNewMessagesInFolderAsync(account.DefaultInboxFolder).WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(newReads, Is.EqualTo(1));
                fixture.Core.Dispose();
                Assert.That(oldDisposed, Is.EqualTo(1));
                Assert.That(newDisposed, Is.EqualTo(1));
            }
            finally
            {
                release.TrySetResult(true);
                await receiving.WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        [Test]
        public async Task UnacceptedCacheCandidateClosesItsMailboxImmediately()
        {
            int created = 0;
            int loserDisposed = 0;
            int winnerDisposed = 0;
            var entered = Signal();
            using var release = new ManualResetEventSlim(false);
            using var fixture = new CoreMailboxFixture(mailboxFactory: _ =>
            {
                bool first = Interlocked.Increment(ref created) == 1;
                var mailbox = new Mock<IMailBox>();
                mailbox.Setup(x => x.Dispose()).Callback(() =>
                {
                    if (first)
                    {
                        Interlocked.Increment(ref loserDisposed);
                    }
                    else
                    {
                        Interlocked.Increment(ref winnerDisposed);
                    }
                });
                if (first)
                {
                    entered.TrySetResult(true);
                    if (!release.Wait(TestTimeout))
                    {
                        throw new TimeoutException("The mailbox factory was not released.");
                    }
                }
                return mailbox.Object;
            });
            await fixture.InitializeAsync().ConfigureAwait(false);
            var account = CreateAccount();
            await fixture.Native.AddAccountAsync(account).WaitAsync(TestTimeout).ConfigureAwait(false);
            Task<IAccountService> firstCall = Task.Run(() => fixture.Core.GetAccountServiceAsync(account.Email, CancellationToken.None));
            try
            {
                await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                var accepted = await fixture.Core.GetAccountServiceAsync(account.Email, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(loserDisposed, Is.Zero);
                release.Set();
                Assert.That(await firstCall.WaitAsync(TestTimeout).ConfigureAwait(false), Is.SameAs(accepted));
                Assert.That(created, Is.EqualTo(2));
                Assert.That(loserDisposed, Is.EqualTo(1));
                Assert.That(winnerDisposed, Is.Zero);
                fixture.Core.Dispose();
                Assert.That(loserDisposed, Is.EqualTo(1));
                Assert.That(winnerDisposed, Is.EqualTo(1));
            }
            finally
            {
                release.Set();
                await firstCall.WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ShutdownWaitsForActiveAccountServiceCall(bool reset)
        {
            var entered = Signal();
            var release = Signal();
            bool hold = false;
            int disposed = 0;
            using var fixture = new CoreMailboxFixture(mailboxFactory: _ =>
            {
                var mailbox = new Mock<IMailBox>();
                mailbox.Setup(x => x.GetMessagesAsync(It.IsAny<Folder>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                    .Returns(async () =>
                    {
                        if (Volatile.Read(ref hold))
                        {
                            entered.TrySetResult(true);
                            await release.Task.ConfigureAwait(false);
                            Assert.That(Volatile.Read(ref disposed), Is.Zero);
                        }
                        return (IReadOnlyList<Message>)Array.Empty<Message>();
                    });
                mailbox.Setup(x => x.Dispose()).Callback(() => Interlocked.Increment(ref disposed));
                return mailbox.Object;
            });
            var account = CreateAccount();
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var service = await fixture.Core.GetAccountServiceAsync(account.Email, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
            Volatile.Write(ref hold, true);
            Task receiving = service.ReceiveNewMessagesInFolderAsync(account.DefaultInboxFolder);
            Task shutdown = Task.CompletedTask;
            try
            {
                await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                shutdown = reset ? fixture.Core.ResetApplicationAsync() : fixture.Core.BeginDispose();
                Assert.Throws<ObjectDisposedException>(() => fixture.Core.GetSecurityManager());
                Assert.That(shutdown.IsCompleted, Is.False);
                Assert.That(disposed, Is.Zero);
                fixture.Storage.Verify(x => x.Dispose(), Times.Never);
                release.TrySetResult(true);
                await Task.WhenAll(receiving, shutdown).WaitAsync(TestTimeout).ConfigureAwait(false);
                fixture.Core.Dispose();
                Assert.That(disposed, Is.EqualTo(1));
            }
            finally
            {
                release.TrySetResult(true);
                await Task.WhenAll(receiving, shutdown).WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        [Test]
        public async Task AccountServiceOperationRejectsLifecycleSelfWaits()
        {
            using var fixture = new CoreMailboxFixture();
            var account = CreateAccount();
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var service = await fixture.Core.GetAccountServiceAsync(account.Email, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
            fixture.Receive = async (_, _) =>
            {
                Assert.Throws<InvalidOperationException>(() => fixture.Core.Dispose());
                Assert.Throws<InvalidOperationException>(() => fixture.Core.ResetApplicationAsync());
                await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Core.InitializeApplicationAsync("account-removal", CancellationToken.None)).ConfigureAwait(false);
                await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Core.DeleteAccountAsync(account, CancellationToken.None)).ConfigureAwait(false);
                return Array.Empty<Message>();
            };
            await service.ReceiveNewMessagesInFolderAsync(account.DefaultInboxFolder).WaitAsync(TestTimeout).ConfigureAwait(false);
            fixture.Storage.Verify(x => x.Dispose(), Times.Never);
            Assert.That(OwnedCount(fixture.Core), Is.EqualTo(1));
        }

        private static IMailBox CreateServerMailbox(Account account, ConcurrentQueue<string> servers)
        {
            string server = account.IncomingServerAddress;
            var mailbox = new Mock<IMailBox>();
            var inbox = new Folder("Inbox", FolderAttributes.Inbox);
            mailbox.Setup(x => x.GetFoldersStructureAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new List<Folder> { inbox });
            mailbox.Setup(x => x.GetDefaultInboxFolderAsync(It.IsAny<CancellationToken>())).ReturnsAsync(inbox);
            Task<IReadOnlyList<Message>> ReadAsync()
            {
                servers.Enqueue(server);
                return Task.FromResult<IReadOnlyList<Message>>(Array.Empty<Message>());
            }
            mailbox.Setup(x => x.GetMessagesAsync(It.IsAny<Folder>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).Returns(ReadAsync);
            mailbox.Setup(x => x.GetLaterMessagesAsync(It.IsAny<Folder>(), It.IsAny<int>(), It.IsAny<Message>(), It.IsAny<CancellationToken>())).Returns(ReadAsync);
            return mailbox.Object;
        }

        private static void ConfigureFolders(CoreMailboxFixture fixture)
        {
            var inbox = new Folder("Inbox", FolderAttributes.Inbox);
            fixture.Mailbox.Setup(x => x.GetFoldersStructureAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new List<Folder> { inbox });
            fixture.Mailbox.Setup(x => x.GetDefaultInboxFolderAsync(It.IsAny<CancellationToken>())).ReturnsAsync(inbox);
        }
    }
}
