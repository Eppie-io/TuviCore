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
using Tuvi.Core.DataStorage;
using Tuvi.Core.DataStorage.Tests.Infrastructure;
using Tuvi.Core.Entities;
using Tuvi.Core.Mail;
using Tuvi.Core.Tests.Infrastructure;
using TuviPgpLib.Entities;
using static Tuvi.Core.Tests.Infrastructure.CoreTestSupport;

namespace Tuvi.Core.Tests
{
    [NonParallelizable]
    public class CoreAtomicAccountDeletionTests
    {
        [Test]
        public async Task DeletionDrainsRetiredServiceBeforeDeletingDataAndKeys()
        {
            int created = 0;
            bool hold = false;
            var entered = Signal();
            var release = Signal();
            var currentClosed = Signal();
            using var fixture = new CoreMailboxFixture(mailboxFactory: _ =>
            {
                int number = Interlocked.Increment(ref created);
                var mailbox = new Mock<IMailBox>();
                var inbox = new Folder("Inbox", FolderAttributes.Inbox);
                mailbox.Setup(x => x.GetFoldersStructureAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new List<Folder> { inbox });
                mailbox.Setup(x => x.GetDefaultInboxFolderAsync(It.IsAny<CancellationToken>())).ReturnsAsync(inbox);
                mailbox.Setup(x => x.GetMessagesAsync(It.IsAny<Folder>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                    .Returns(async () =>
                    {
                        if (number == 1 && Volatile.Read(ref hold))
                        {
                            entered.TrySetResult(true);
                            await release.Task.ConfigureAwait(false);
                        }
                        return (IReadOnlyList<Message>)Array.Empty<Message>();
                    });
                mailbox.Setup(x => x.Dispose()).Callback(() =>
                {
                    if (number == 2)
                    {
                        currentClosed.TrySetResult(true);
                    }
                });
                return mailbox.Object;
            });
            var account = CreateAccount();
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var old = await fixture.Core.GetAccountServiceAsync(account.Email, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
            Volatile.Write(ref hold, true);
            Task reading = old.ReceiveNewMessagesInFolderAsync(account.DefaultInboxFolder);
            Task deletion = Task.CompletedTask;
            try
            {
                await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                var updated = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
                updated.OutgoingServerAddress = "replacement.example.test";
                await fixture.Core.UpdateAccountAsync(updated, OAuthUpdateMode.PreserveCurrent).WaitAsync(TestTimeout).ConfigureAwait(false);
                await fixture.Native.AddMessageAsync(account.Email, new Message
                {
                    Id = 19,
                    Folder = account.DefaultInboxFolder,
                    Subject = "Owned history"
                }).WaitAsync(TestTimeout).ConfigureAwait(false);
                await fixture.Native.AddDecMessageAsync(account.Email, new DecMessage
                {
                    FolderName = "Lost",
                    Hash = "history",
                    MimeBody = new byte[] { 3, 5, 8 }
                }).WaitAsync(TestTimeout).ConfigureAwait(false);
                deletion = fixture.Core.DeleteAccountAsync(account, CancellationToken.None);
                await currentClosed.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(reading.IsCompleted, Is.False);
                Assert.That(deletion.IsCompleted, Is.False);
                fixture.Storage.Verify(x => x.DeleteAccountAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()), Times.Never);
                fixture.Security.Verify(x => x.RemovePgpKeys(It.IsAny<Account>()), Times.Never);
                release.TrySetResult(true);
                await Task.WhenAll(reading, deletion).WaitAsync(TestTimeout).ConfigureAwait(false);
                fixture.Storage.Verify(x => x.DeleteFolderAsync(It.IsAny<Account>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
                var replacement = CreateAccount();
                await fixture.Core.AddAccountAsync(replacement).WaitAsync(TestTimeout).ConfigureAwait(false);
                await Scheduler(fixture.Core, replacement).GetActionTask().WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(replacement.Id, Is.Not.EqualTo(account.Id));
                Assert.That(await fixture.Native.IsMessageExistAsync(replacement.Email, "Inbox", 19).WaitAsync(TestTimeout).ConfigureAwait(false), Is.False);
                Assert.That(await fixture.Native.GetDecMessagesAsync(replacement.Email, new Folder("Lost", FolderAttributes.None), 0).WaitAsync(TestTimeout).ConfigureAwait(false), Is.Empty);
            }
            finally
            {
                release.TrySetResult(true);
                await Task.WhenAll(reading, deletion).WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        [Test]
        public async Task DelayedUpdatePublishesStoredSettingsAndPollsTheSecondServer()
        {
            var servers = new List<string>();
            var notifications = new List<string>();
            using var fixture = new CoreMailboxFixture(mailboxFactory: account =>
            {
                string server = account.IncomingServerAddress;
                var mailbox = new Mock<IMailBox>();
                mailbox.Setup(x => x.GetMessagesAsync(It.IsAny<Folder>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                    .Returns(() =>
                    {
                        lock (servers)
                        {
                            servers.Add(server);
                        }
                        return Task.FromResult<IReadOnlyList<Message>>(Array.Empty<Message>());
                    });
                return mailbox.Object;
            });
            var account = CreateAccount();
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            fixture.Core.AccountUpdated += (_, args) => notifications.Add(args.Account.IncomingServerAddress);
            var entered = Signal();
            var release = Signal();
            int writes = 0;
            fixture.Storage.Setup(x => x.UpdateAccountAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()))
                .Returns(async (Account value, CancellationToken token) =>
                {
                    await fixture.Native.UpdateAccountAsync(value, token).ConfigureAwait(false);
                    if (Interlocked.Increment(ref writes) == 1)
                    {
                        entered.TrySetResult(true);
                        await release.Task.ConfigureAwait(false);
                    }
                });
            var first = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            first.IncomingServerAddress = "first.example.test";
            var second = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            second.IncomingServerAddress = "second.example.test";
            second.SynchronizationInterval = 20;
            Task updating = fixture.Core.UpdateAccountAsync(first, OAuthUpdateMode.PreserveCurrent);
            Task following = Task.CompletedTask;
            try
            {
                await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                following = fixture.Core.UpdateAccountAsync(second, OAuthUpdateMode.PreserveCurrent);
                Assert.That(following.IsCompleted, Is.False);
                Assert.That(writes, Is.EqualTo(1));
                release.TrySetResult(true);
                await Task.WhenAll(updating, following).WaitAsync(TestTimeout).ConfigureAwait(false);
                await fixture.Core.CheckForNewInboxMessagesAsync().WaitAsync(TestTimeout).ConfigureAwait(false);
                var stored = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.Multiple(() =>
                {
                    Assert.That(stored.IncomingServerAddress, Is.EqualTo("second.example.test"));
                    Assert.That(notifications.Last(), Is.EqualTo("second.example.test"));
                    Assert.That(servers.Last(), Is.EqualTo("second.example.test"));
                    Assert.That(Scheduler(fixture.Core, account).Interval, Is.EqualTo(TimeSpan.FromMinutes(20).TotalMilliseconds));
                    Assert.That(writes, Is.EqualTo(2));
                });
            }
            finally
            {
                release.TrySetResult(true);
                await Task.WhenAll(updating, following).WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        [Test]
        public async Task FailedFinalSqlDeleteRollsBackHistoryAndRestoresSynchronization()
        {
            using var fixture = new CoreMailboxFixture(storageFactory: StorageTestAccess.Create);
            var account = CreateAccount();
            int reads = 0;
            fixture.Receive = (_, _) =>
            {
                Interlocked.Increment(ref reads);
                return Task.FromResult<IReadOnlyList<Message>>(Array.Empty<Message>());
            };
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var message = new Message
            {
                Id = 17,
                Folder = account.DefaultInboxFolder,
                Subject = "Preserved subject",
                TextBody = "Preserved body"
            };
            await fixture.Native.AddMessageAsync(account.Email, message).WaitAsync(TestTimeout).ConfigureAwait(false);
            await fixture.Native.AddDecMessageAsync(account.Email, new DecMessage
            {
                FolderName = "Missing",
                Hash = "preserved",
                MimeBody = new byte[] { 2, 7, 9 }
            }).WaitAsync(TestTimeout).ConfigureAwait(false);
            fixture.Native.SavePgpSecretKeys(new PgpSecretKeyBundle { Data = new byte[] { 1, 4, 6 } });
            await StorageTestAccess.SeedProtonAsync(fixture.Native, account.Id, "Preserved Proton subject").WaitAsync(TestTimeout).ConfigureAwait(false);
            await StorageTestAccess.ExecuteAsync(fixture.Native, connection => connection.Execute(
                "CREATE TRIGGER reject_account_delete BEFORE DELETE ON Account BEGIN SELECT RAISE(ABORT, 'Account delete blocked'); END")).WaitAsync(TestTimeout).ConfigureAwait(false);
            int deleted = 0;
            fixture.Core.AccountDeleted += (_, _) => ++deleted;
            var error = await Assert.ThrowsAsync<DataBaseException>(() => fixture.Core.DeleteAccountAsync(account, CancellationToken.None).WaitAsync(TestTimeout)).ConfigureAwait(false);
            Assert.That(error.InnerException.Message, Does.Contain("Account delete blocked"));
            Assert.That(await StorageTestAccess.ProtonCountsAsync(fixture.Native, account.Id).WaitAsync(TestTimeout).ConfigureAwait(false), Is.All.EqualTo(1));
            var protonMessages = await ((Tuvi.Proton.IStorage)fixture.Native).GetMessagesAsync(account.Id, "shared-label", 0, true, 10).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(protonMessages.Single().Subject, Is.EqualTo("Preserved Proton subject"));
            var stored = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(stored.AuthData, Is.EqualTo(account.AuthData));
            Assert.That(stored.FoldersStructure.Select(x => x.Id), Does.Contain(account.DefaultInboxFolder.Id));
            var saved = await fixture.Native.GetMessageAsync(account.Email, account.DefaultInboxFolder.FullName, message.Id).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(saved, Is.Not.Null);
            Assert.That(saved.TextBody, Is.EqualTo("Preserved body"));
            Assert.That((await fixture.Native.GetDecMessagesAsync(account.Email, new Folder("Missing", FolderAttributes.None), 0).WaitAsync(TestTimeout).ConfigureAwait(false)).Single().MimeBody, Is.EqualTo(new byte[] { 2, 7, 9 }));
            Assert.That((await fixture.Native.GetPgpSecretKeysAsync().WaitAsync(TestTimeout).ConfigureAwait(false)).Data, Is.EqualTo(new byte[] { 1, 4, 6 }));
            fixture.Security.Verify(x => x.RemovePgpKeys(It.IsAny<Account>()), Times.Never);
            Assert.That(deleted, Is.Zero);
            Assert.That(OwnedCount(fixture.Core), Is.EqualTo(1));
            await Scheduler(fixture.Core, account).GetActionTask().WaitAsync(TestTimeout).ConfigureAwait(false);
            int before = Volatile.Read(ref reads);
            await fixture.Core.CheckForNewInboxMessagesAsync().WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(Volatile.Read(ref reads), Is.GreaterThan(before));
        }

        [Test]
        public async Task CommittedNotificationFailureStillFinalizesAndRejectsAnotherDeletion()
        {
            using var fixture = new CoreMailboxFixture(storageFactory: StorageTestAccess.Create);
            var account = CreateAccount();
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var message = new Message
            {
                Id = 7,
                Folder = account.DefaultInboxFolder,
                Subject = "Unread message",
                IsMarkedAsRead = false
            };
            message.From.Add(new EmailAddress("sender@example.test"));
            message.To.Add(account.Email);
            await fixture.Native.AddMessageAsync(account.Email, message).WaitAsync(TestTimeout).ConfigureAwait(false);
            await fixture.Core.GetCompositeAccountsAsync(CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
            var entered = Signal();
            using var release = new ManualResetEventSlim(false);
            var failure = new IOException("Contact notification failed after commit");
            void FailNotification(object sender, ContactChangedEventArgs args)
            {
                entered.TrySetResult(true);
                if (!release.Wait(TestTimeout))
                {
                    throw new TimeoutException("The contact notification was not released.");
                }
                throw failure;
            }
            int deleted = 0;
            fixture.Core.AccountDeleted += (_, _) => ++deleted;
            void ForwardNotification(object sender, ContactChangedEventArgs args) => fixture.Storage.Raise(x => x.ContactChanged += null, args);
            fixture.Core.ContactChanged += FailNotification;
            fixture.Native.ContactChanged += ForwardNotification;
            Task first = fixture.Core.DeleteAccountAsync(account, CancellationToken.None);
            try
            {
                await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Core.DeleteAccountAsync(CreateAccount(), CancellationToken.None).WaitAsync(TestTimeout)).ConfigureAwait(false);
                release.Set();
                var actual = await Assert.ThrowsAsync<IOException>(() => first.WaitAsync(TestTimeout)).ConfigureAwait(false);
                Assert.That(actual, Is.SameAs(failure));
                Assert.That(await fixture.Native.ExistsAccountWithEmailAddressAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false), Is.False);
                Assert.That(await StorageTestAccess.ReadAsync(fixture.Native, connection => connection.ExecuteScalar<int>("SELECT COUNT(*) FROM Message WHERE Pk = ?", message.Pk)).WaitAsync(TestTimeout).ConfigureAwait(false), Is.Zero);
                Assert.That(await fixture.Core.GetCompositeAccountsAsync(CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false), Is.Empty);
                fixture.Security.Verify(x => x.RemovePgpKeys(It.Is<Account>(value => value.Id == account.Id)), Times.Once);
                Assert.That(deleted, Is.EqualTo(1));
                Assert.That(OwnedCount(fixture.Core), Is.Zero);
            }
            finally
            {
                release.Set();
                fixture.Native.ContactChanged -= ForwardNotification;
                fixture.Core.ContactChanged -= FailNotification;
                try
                {
                    await first.WaitAsync(TestTimeout).ConfigureAwait(false);
                }
                catch (IOException ex) when (ReferenceEquals(ex, failure))
                {
                }
            }
        }
    }
}
