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
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Tuvi.Core.Entities;
using Tuvi.Core.Impl.CredentialsManagement;
using Tuvi.Core.Mail;
using Tuvi.Core.Tests.Infrastructure;
using static Tuvi.Core.Tests.Infrastructure.CoreTestSupport;

namespace Tuvi.Core.Tests
{
    [NonParallelizable]
    public class CoreCompositeLifetimeTests
    {
        [TestCase(false)]
        [TestCase(true)]
        public async Task ColdViewsUseStorageUntilAMailOperationNeedsTheService(bool history)
        {
            int creations = 0;
            bool reject = true;
            var probe = new MailboxProbe();
            using var fixture = new CoreMailboxFixture(mailboxFactory: _ =>
            {
                Interlocked.Increment(ref creations);
                if (reject)
                {
                    throw new IOException("The mailbox factory must not be used for local views.");
                }
                return probe.Mailbox.Object;
            });
            var account = CreateAccount("cold-view");
            await fixture.CreateStorageAsync(account).ConfigureAwait(false);
            await fixture.Native.AddMessageAsync(account.Email, new Message
            {
                Id = 91,
                Folder = account.DefaultInboxFolder,
                Subject = "Local history",
                TextBody = "Stored without a mailbox"
            }).WaitAsync(TestTimeout).ConfigureAwait(false);
            fixture.Storage.Setup(x => x.GetEarlierMessagesInFoldersAsync(It.IsAny<IEnumerable<Folder>>(), It.IsAny<int>(), It.IsAny<Message>(), It.IsAny<CancellationToken>()))
                .Returns(fixture.Native.GetEarlierMessagesInFoldersAsync);
            if (history)
            {
                var messages = await fixture.Core.GetAllEarlierMessagesAsync(1, null, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(messages.Single().Subject, Is.EqualTo("Local history"));
                Assert.That(messages.Single().TextBody, Is.EqualTo("Stored without a mailbox"));
            }
            var folder = (await fixture.Core.GetCompositeAccountsAsync(CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false)).Single().DefaultInboxFolder;
            Assert.That(creations, Is.Zero);
            reject = false;
            await folder.ReceiveNewMessagesAsync().WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(creations, Is.EqualTo(1));
            Assert.That(probe.Reads, Is.EqualTo(1));
        }

        [Test]
        public async Task DelayedAccountListDoesNotAffectTheNextSnapshot()
        {
            using var fixture = new CoreMailboxFixture(mailboxFactory: _ => throw new IOException("A list cannot prepare a mailbox."));
            var account = CreateAccount("delayed-list");
            await fixture.CreateStorageAsync(account).ConfigureAwait(false);
            var entered = Signal();
            var release = Signal();
            int reads = 0;
            fixture.Storage.Setup(x => x.GetAccountsAsync(It.IsAny<CancellationToken>())).Returns(async (CancellationToken token) =>
            {
                var snapshot = await fixture.Native.GetAccountsAsync(token).ConfigureAwait(false);
                if (Interlocked.Increment(ref reads) == 1)
                {
                    entered.TrySetResult(true);
                    await release.Task.ConfigureAwait(false);
                }
                return snapshot;
            });
            var delayed = fixture.Core.GetCompositeAccountsAsync(CancellationToken.None);
            try
            {
                await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                await fixture.Core.DeleteAccountAsync(account, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(await fixture.Core.GetCompositeAccountsAsync(CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false), Is.Empty);
                release.TrySetResult(true);
                await delayed.WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(await fixture.Core.GetCompositeAccountsAsync(CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false), Is.Empty);
            }
            finally
            {
                release.TrySetResult(true);
                await delayed.WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        public async Task LocalAccountViewsPreserveGroupsAndMergeFolderNamesIgnoringCase(int groupKind)
        {
            using var fixture = new CoreMailboxFixture(mailboxFactory: _ => throw new IOException("Local groups cannot prepare mailboxes."));
            await fixture.CreateStorageAsync().ConfigureAwait(false);
            var group = new AccountGroup { Name = "Saved group" };
            if (groupKind == 1)
            {
                await fixture.Native.AddAccountGroupAsync(group).WaitAsync(TestTimeout).ConfigureAwait(false);
            }
            var first = CreateAccount("first-member");
            var second = CreateAccount("second-member");
            first.GroupId = second.GroupId = groupKind == 1 ? group.Id : groupKind == 2 ? 42 : 0;
            second.DefaultInboxFolder.FullName = "INBOX";
            await fixture.Native.AddAccountAsync(first).WaitAsync(TestTimeout).ConfigureAwait(false);
            await fixture.Native.AddAccountAsync(second).WaitAsync(TestTimeout).ConfigureAwait(false);
            var result = await fixture.Core.GetCompositeAccountsAsync(CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(result.Count, Is.EqualTo(groupKind == 0 ? 2 : 1));
            Assert.That(result.SelectMany(x => x.Accounts).Select(x => x.Id), Is.EquivalentTo(new[] { first.Id, second.Id }));
            foreach (var composite in result)
            {
                Assert.That(composite.FoldersStructure.Count, Is.EqualTo(1));
                Assert.That(composite.DefaultInboxFolder.Folders.Select(x => x.AccountId), Is.EquivalentTo(composite.Accounts.Select(x => x.Id)));
            }
            if (groupKind == 2)
            {
                Assert.That(result.Single().Accounts.All(x => x.GroupId == 0), Is.True);
            }
        }

        [Test]
        public async Task ExistingHybridAccountDoesNotCreateAnotherGroupWhenTheServiceCacheIsEmpty()
        {
            const string key = "aewcimjjec6kjyk5nv8vy3tvsdwkpbzbyexhswmg3vyemmmk9mce4";
            using var fixture = new CoreMailboxFixture(mailboxFactory: _ => throw new IOException("The existing hybrid does not need a mailbox."));
            var account = CreateAccount("hybrid-owner");
            var hybrid = CreateAccount("existing-hybrid");
            hybrid.Email = account.Email.MakeHybrid(key);
            hybrid.Type = MailBoxType.Hybrid;
            await fixture.CreateStorageAsync(account, hybrid).ConfigureAwait(false);
            fixture.Security.Setup(x => x.GetEmailPublicKeyStringAsync(account.Email, It.IsAny<CancellationToken>())).ReturnsAsync(key);
            await fixture.Core.CreateHybridAccountAsync(account, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
            fixture.Storage.Verify(x => x.AddAccountGroupAsync(It.IsAny<AccountGroup>(), It.IsAny<CancellationToken>()), Times.Never);
            fixture.Storage.Verify(x => x.AddAccountAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()), Times.Never);
            Assert.That((await fixture.Native.GetAccountsAsync().WaitAsync(TestTimeout).ConfigureAwait(false)).Select(x => x.Id), Is.EquivalentTo(new[] { account.Id, hybrid.Id }));
            Assert.That(await fixture.Native.GetAccountGroupsAsync().WaitAsync(TestTimeout).ConfigureAwait(false), Is.Empty);
        }

        [Test]
        public async Task OpenFolderUsesCurrentServiceAfterOAuthRotation()
        {
            bool receive = false;
            using var fixture = new CoreMailboxFixture(mailboxFactory: settings =>
            {
                var token = ((OAuth2Data)settings.AuthData).RefreshToken;
                var probe = new MailboxProbe(folder =>
                {
                    if (!receive)
                    {
                        return Array.Empty<Message>();
                    }
                    Assert.That(token, Is.EqualTo("after-rotation"));
                    return new[] { new Message {
Id = 32,
Folder = folder,
Subject = "New mailbox message",
TextBody = "New mailbox body"
} };
                });
                return probe.Mailbox.Object;
            });
            fixture.Storage.Setup(x => x.GetUnreadMessagesCountAsync(It.IsAny<EmailAddress>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(fixture.Native.GetUnreadMessagesCountAsync);
            var account = OAuthAccount("rotation", "before-rotation");
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            await fixture.Native.AddMessageAsync(account.Email, new Message
            {
                Id = 31,
                Folder = account.DefaultInboxFolder,
                Subject = "Saved unread message",
                IsMarkedAsRead = false
            }).WaitAsync(TestTimeout).ConfigureAwait(false);
            var folder = (await fixture.Core.GetCompositeAccountsAsync(CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false)).Single().DefaultInboxFolder;
            Assert.That(await folder.GetUnreadMessagesCountAsync(CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false), Is.EqualTo(1));
            int notifications = 0;
            fixture.Core.AccountUpdated += (_, _) => Interlocked.Increment(ref notifications);
            var refresher = new Mock<ITokenRefresher>();
            refresher.Setup(x => x.RefreshTokenAsync(It.IsAny<string>(), "before-rotation", It.IsAny<CancellationToken>()))
                .ReturnsAsync(new AuthToken
                {
                    ExpiresIn = TimeSpan.FromHours(1),
                    AccessToken = "new-access",
                    RefreshToken = "after-rotation"
                });
            using var manager = CredentialsManagerCreator.GetCredentialsProvider(fixture.Native, refresher.Object);
            var provider = manager.CreateIncomingCredentialsProvider(await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false));
            await provider.GetCredentialsAsync(new HashSet<string>(), CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
            var stored = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(((OAuth2Data)stored.AuthData).RefreshToken, Is.EqualTo("after-rotation"));
            Assert.That(notifications, Is.Zero);
            Assert.That(await folder.GetUnreadMessagesCountAsync(CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false), Is.EqualTo(1));
            receive = true;
            var loaded = await folder.ReceiveNewMessagesAsync().WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(loaded.Select(x => x.Subject), Is.EqualTo(new[] { "New mailbox message" }));
            Assert.That(loaded.Single().TextBody, Is.EqualTo("New mailbox body"));
            Assert.That((await fixture.Native.GetMessageAsync(account.Email, account.DefaultInboxFolder.FullName, 32).WaitAsync(TestTimeout).ConfigureAwait(false)).Subject,
                Is.EqualTo("New mailbox message"));
            refresher.Verify(x => x.RefreshTokenAsync(It.IsAny<string>(), "before-rotation", It.IsAny<CancellationToken>()), Times.Once);
        }

        [Test]
        public async Task MessageCommandSelectsServiceAfterEnumerationAndExecutesOnce()
        {
            var probes = new List<MailboxProbe>();
            using var fixture = new CoreMailboxFixture(mailboxFactory: _ =>
            {
                var probe = new MailboxProbe();
                probes.Add(probe);
                return probe.Mailbox.Object;
            });
            fixture.Storage.Setup(x => x.UpdateMessagesFlagsAsync(It.IsAny<EmailAddress>(), It.IsAny<IEnumerable<Message>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .Returns(fixture.Native.UpdateMessagesFlagsAsync);
            var account = CreateAccount("commands");
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var saved = new Message
            {
                Id = 51,
                Folder = account.DefaultInboxFolder,
                Subject = "Read flag",
                IsMarkedAsRead = false
            };
            await fixture.Native.AddMessageAsync(account.Email, saved).WaitAsync(TestTimeout).ConfigureAwait(false);
            using var messages = new PausedMessages(saved);
            Task first = Task.Run(() => fixture.Core.MarkMessagesAsReadAsync(messages, CancellationToken.None));
            try
            {
                await messages.Entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                var changed = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
                changed.OutgoingServerAddress = "changed.example.test";
                await fixture.Core.UpdateAccountAsync(changed, OAuthUpdateMode.PreserveCurrent).WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(probes.Count, Is.EqualTo(2));
                messages.Release.Set();
                await first.WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That((await fixture.Native.GetMessageAsync(account.Email, saved.Folder.FullName, saved.Id).WaitAsync(TestTimeout).ConfigureAwait(false)).IsMarkedAsRead, Is.True);
                Assert.That(probes.Sum(x => x.MarkCalls), Is.EqualTo(1));
                saved.IsMarkedAsRead = false;
                await fixture.Native.UpdateMessagesFlagsAsync(account.Email, new[] { saved }, true).WaitAsync(TestTimeout).ConfigureAwait(false);
                await fixture.Core.MarkMessagesAsReadAsync(new[] { saved }, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That((await fixture.Native.GetMessageAsync(account.Email, saved.Folder.FullName, saved.Id).WaitAsync(TestTimeout).ConfigureAwait(false)).IsMarkedAsRead, Is.True);
                Assert.That(probes[0].MarkCalls, Is.Zero);
                Assert.That(probes[1].MarkCalls, Is.EqualTo(2));
            }
            finally
            {
                messages.Release.Set();
                await first.WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        [Test]
        public async Task OldFolderCannotUseReplacementAccountWithTheSameEmail()
        {
            var probes = new List<MailboxProbe>();
            using var fixture = new CoreMailboxFixture(mailboxFactory: _ =>
            {
                var probe = new MailboxProbe();
                probes.Add(probe);
                return probe.Mailbox.Object;
            });
            fixture.Storage.Setup(x => x.GetUnreadMessagesCountAsync(It.IsAny<EmailAddress>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(fixture.Native.GetUnreadMessagesCountAsync);
            var original = CreateAccount("replaced");
            await fixture.InitializeAndWaitAsync(original).ConfigureAwait(false);
            var oldFolder = (await fixture.Core.GetCompositeAccountsAsync(CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false)).Single().DefaultInboxFolder;
            await fixture.Core.DeleteAccountAsync(original, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
            var replacement = CreateAccount("replaced");
            await fixture.Core.AddAccountAsync(replacement).WaitAsync(TestTimeout).ConfigureAwait(false);
            await Scheduler(fixture.Core, replacement).GetActionTask().WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(replacement.Id, Is.Not.EqualTo(original.Id));
            var current = probes.Last();
            int before = current.Reads;
            oldFolder.Folders.Single().Account = replacement;
            await Assert.ThrowsAsync<AccountIsNotExistInDatabaseException>(() => oldFolder.GetUnreadMessagesCountAsync(CancellationToken.None).WaitAsync(TestTimeout)).ConfigureAwait(false);
            await Assert.ThrowsAsync<AccountIsNotExistInDatabaseException>(() => oldFolder.ReceiveNewMessagesAsync().WaitAsync(TestTimeout)).ConfigureAwait(false);
            await Assert.ThrowsAsync<AccountIsNotExistInDatabaseException>(() => fixture.Core.CheckForNewMessagesInFolderAsync(oldFolder).WaitAsync(TestTimeout)).ConfigureAwait(false);
            Assert.That(current.Reads, Is.EqualTo(before));
            var fresh = (await fixture.Core.GetCompositeAccountsAsync(CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false)).Single().DefaultInboxFolder;
            Assert.That(await fresh.GetUnreadMessagesCountAsync(CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false), Is.Zero);
            await fresh.ReceiveNewMessagesAsync().WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(current.Reads, Is.EqualTo(before + 1));
            await fixture.Core.CheckForNewMessagesInFolderAsync(fresh).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(current.Reads, Is.EqualTo(before + 2));
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        [TestCase(4)]
        [TestCase(5)]
        [TestCase(6)]
        [TestCase(7)]
        public async Task OldAndMixedMessagesCannotChangeAReplacementAccount(int command)
        {
            using var fixture = new CoreMailboxFixture();
            fixture.Storage.Setup(x => x.DeleteMessagesAsync(It.IsAny<EmailAddress>(), It.IsAny<string>(), It.IsAny<IEnumerable<uint>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .Returns(fixture.Native.DeleteMessagesAsync);
            fixture.Storage.Setup(x => x.UpdateMessagesFlagsAsync(It.IsAny<EmailAddress>(), It.IsAny<IEnumerable<Message>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .Returns(fixture.Native.UpdateMessagesFlagsAsync);
            var original = CreateAccount("message-identity");
            await fixture.InitializeAndWaitAsync(original).ConfigureAwait(false);
            var stale = new Message
            {
                Id = 81,
                Folder = original.DefaultInboxFolder,
                Subject = "Old message",
                IsMarkedAsRead = command == 4,
                IsFlagged = command == 6
            };
            await fixture.Native.AddMessageAsync(original.Email, stale).WaitAsync(TestTimeout).ConfigureAwait(false);
            await fixture.Core.DeleteAccountAsync(original, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
            var current = CreateAccount("message-identity");
            current.FoldersStructure.Add(new Folder("Archive", FolderAttributes.None) { Account = current });
            fixture.Mailbox.Setup(x => x.GetFoldersStructureAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => current.FoldersStructure);
            fixture.Mailbox.Setup(x => x.GetDefaultInboxFolderAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => current.DefaultInboxFolder);
            await fixture.Core.AddAccountAsync(current).WaitAsync(TestTimeout).ConfigureAwait(false);
            await Scheduler(fixture.Core, current).GetActionTask().WaitAsync(TestTimeout).ConfigureAwait(false);
            var saved = new Message
            {
                Id = stale.Id,
                Folder = current.DefaultInboxFolder,
                Subject = "Current message",
                TextBody = "Current body",
                IsMarkedAsRead = command == 4,
                IsFlagged = command == 6
            };
            await fixture.Native.AddMessageAsync(current.Email, saved).WaitAsync(TestTimeout).ConfigureAwait(false);
            var archive = (await fixture.Core.GetCompositeAccountsAsync(CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false)).Single()
                .FoldersStructure.Single(folder => folder.FullName == "Archive");
            var service = await fixture.Core.GetAccountServiceAsync(current.Email, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
            Task CommandAsync(params Message[] batch) => command switch
            {
                0 => fixture.Core.DeleteMessagesAsync(batch, CancellationToken.None),
                1 => fixture.Core.MoveMessagesAsync(batch, archive, CancellationToken.None),
                2 => service.MoveMessagesAsync(current.DefaultInboxFolder, archive.Folders.Single(), batch, CancellationToken.None),
                3 => service.MarkMessagesAsReadAsync(batch),
                4 => service.MarkMessagesAsUnReadAsync(batch),
                5 => service.FlagMessagesAsync(batch),
                6 => service.UnflagMessagesAsync(batch),
                _ => service.DeleteMessagesAsync(current.DefaultInboxFolder, batch, CancellationToken.None)
            };
            await Assert.ThrowsAsync<AccountIsNotExistInDatabaseException>(() => CommandAsync(stale).WaitAsync(TestTimeout)).ConfigureAwait(false);
            if (command > 1)
            {
                await Assert.ThrowsAsync<AccountIsNotExistInDatabaseException>(() => CommandAsync(saved, stale).WaitAsync(TestTimeout)).ConfigureAwait(false);
                Assert.That(saved.IsMarkedAsRead, Is.EqualTo(command == 4));
                Assert.That(saved.IsFlagged, Is.EqualTo(command == 6));
                Assert.That(stale.IsMarkedAsRead, Is.EqualTo(command == 4));
                Assert.That(stale.IsFlagged, Is.EqualTo(command == 6));
            }
            VerifyRemoteCalls(0);
            fixture.Storage.Verify(x => x.DeleteMessagesAsync(It.IsAny<EmailAddress>(), It.IsAny<string>(), It.IsAny<IEnumerable<uint>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
            fixture.Storage.Verify(x => x.UpdateMessagesFlagsAsync(It.IsAny<EmailAddress>(), It.IsAny<IEnumerable<Message>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
            var retained = await fixture.Native.GetMessageAsync(current.Email, current.DefaultInboxFolder.FullName, saved.Id).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(retained.Subject, Is.EqualTo("Current message"));
            Assert.That(retained.TextBody, Is.EqualTo("Current body"));
            Assert.That(retained.IsMarkedAsRead, Is.EqualTo(command == 4));
            Assert.That(retained.IsFlagged, Is.EqualTo(command == 6));
            await CommandAsync(saved).WaitAsync(TestTimeout).ConfigureAwait(false);
            VerifyRemoteCalls(1);
            if (command is 0 or 1 or 2 or 7)
            {
                Assert.That(await fixture.Native.IsMessageExistAsync(current.Email, current.DefaultInboxFolder.FullName, saved.Id).WaitAsync(TestTimeout).ConfigureAwait(false), Is.False);
            }
            else
            {
                var updated = await fixture.Native.GetMessageAsync(current.Email, current.DefaultInboxFolder.FullName, saved.Id).WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(updated.IsMarkedAsRead, Is.EqualTo(command == 3));
                Assert.That(updated.IsFlagged, Is.EqualTo(command == 5));
            }

            void VerifyRemoteCalls(int count)
            {
                fixture.Mailbox.Verify(x => x.DeleteMessagesAsync(It.IsAny<IReadOnlyList<uint>>(), It.IsAny<Folder>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Exactly(command is 0 or 7 ? count : 0));
                fixture.Mailbox.Verify(x => x.MoveMessagesAsync(It.IsAny<IReadOnlyList<uint>>(), It.IsAny<Folder>(), It.IsAny<Folder>(), It.IsAny<CancellationToken>()), Times.Exactly(command is 1 or 2 ? count : 0));
                fixture.Mailbox.Verify(x => x.MarkMessagesAsReadAsync(It.IsAny<IEnumerable<Message>>(), It.IsAny<CancellationToken>()), Times.Exactly(command == 3 ? count : 0));
                fixture.Mailbox.Verify(x => x.MarkMessagesAsUnReadAsync(It.IsAny<IEnumerable<Message>>(), It.IsAny<CancellationToken>()), Times.Exactly(command == 4 ? count : 0));
                fixture.Mailbox.Verify(x => x.FlagMessagesAsync(It.IsAny<IEnumerable<Message>>(), It.IsAny<CancellationToken>()), Times.Exactly(command == 5 ? count : 0));
                fixture.Mailbox.Verify(x => x.UnflagMessagesAsync(It.IsAny<IEnumerable<Message>>(), It.IsAny<CancellationToken>()), Times.Exactly(command == 6 ? count : 0));
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task DirectMessageCommandsEnumerateOnceAndAcceptUnsavedMessages(bool flag)
        {
            using var fixture = new CoreMailboxFixture();
            var account = CreateAccount("single-enumeration");
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var service = await fixture.Core.GetAccountServiceAsync(account.Email, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
            await CommandAsync(Array.Empty<Message>()).WaitAsync(TestTimeout).ConfigureAwait(false);
            var message = new Message { Folder = account.DefaultInboxFolder };
            int enumerations = 0;
            await CommandAsync(Messages()).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(enumerations, Is.EqualTo(1));
            Assert.That(flag ? message.IsFlagged : message.IsMarkedAsRead, Is.True);
            fixture.Mailbox.Verify(x => x.FlagMessagesAsync(It.IsAny<IEnumerable<Message>>(), It.IsAny<CancellationToken>()), Times.Exactly(flag ? 2 : 0));
            fixture.Mailbox.Verify(x => x.MarkMessagesAsReadAsync(It.IsAny<IEnumerable<Message>>(), It.IsAny<CancellationToken>()), Times.Exactly(flag ? 0 : 1));

            Task CommandAsync(IEnumerable<Message> batch) => flag ? service.FlagMessagesAsync(batch) : service.MarkMessagesAsReadAsync(batch);
            IEnumerable<Message> Messages()
            {
                if (++enumerations != 1)
                {
                    throw new InvalidOperationException("The batch was enumerated twice.");
                }
                yield return message;
            }
        }

        private sealed class MailboxProbe
        {
            internal readonly Mock<IMailBox> Mailbox = new Mock<IMailBox>();
            internal int Reads;
            internal int MarkCalls;
            internal int Disposed;

            internal MailboxProbe(Func<Folder, IReadOnlyList<Message>> receive = null)
            {
                var inbox = new Folder("Inbox", FolderAttributes.Inbox);
                Mailbox.Setup(x => x.GetFoldersStructureAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new List<Folder> { inbox });
                Mailbox.Setup(x => x.GetDefaultInboxFolderAsync(It.IsAny<CancellationToken>())).ReturnsAsync(inbox);
                Mailbox.Setup(x => x.GetMessagesAsync(It.IsAny<Folder>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                    .Returns((Folder folder, int count, CancellationToken token) => ReadAsync(folder));
                Mailbox.Setup(x => x.GetLaterMessagesAsync(It.IsAny<Folder>(), It.IsAny<int>(), It.IsAny<Message>(), It.IsAny<CancellationToken>()))
                    .Returns((Folder folder, int count, Message last, CancellationToken token) => ReadAsync(folder));
                Mailbox.Setup(x => x.MarkMessagesAsReadAsync(It.IsAny<IEnumerable<Message>>(), It.IsAny<CancellationToken>()))
                    .Returns(() =>
                    {
                        Interlocked.Increment(ref MarkCalls);
                        return Task.CompletedTask;
                    });
                Mailbox.Setup(x => x.Dispose()).Callback(() => Interlocked.Increment(ref Disposed));

                Task<IReadOnlyList<Message>> ReadAsync(Folder folder)
                {
                    Interlocked.Increment(ref Reads);
                    return Task.FromResult(receive?.Invoke(folder) ?? Array.Empty<Message>());
                }
            }
        }

        private sealed class PausedMessages : IEnumerable<Message>, IDisposable
        {
            private readonly Message _message;
            private int _paused;
            internal readonly TaskCompletionSource<bool> Entered = Signal();
            internal readonly ManualResetEventSlim Release = new ManualResetEventSlim(false);

            internal PausedMessages(Message message)
            {
                _message = message;
            }

            public IEnumerator<Message> GetEnumerator()
            {
                yield return _message;
                if (Interlocked.Exchange(ref _paused, 1) == 0)
                {
                    Entered.TrySetResult(true);
                    if (!Release.Wait(TestTimeout))
                    {
                        throw new TimeoutException("Message enumeration was not released.");
                    }
                }
            }

            IEnumerator IEnumerable.GetEnumerator()
            {
                return GetEnumerator();
            }
            public void Dispose()
            {
                Release.Dispose();
            }
        }
    }
}
