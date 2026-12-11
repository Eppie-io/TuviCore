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
using Tuvi.Core.Mail;
using Tuvi.Core.Tests.Infrastructure;
using static Tuvi.Core.Tests.Infrastructure.CoreTestSupport;

namespace Tuvi.Core.Tests
{
    [NonParallelizable]
    public class CoreDraftOwnershipTests
    {
        [TestCase(0, false)]
        [TestCase(0, true)]
        [TestCase(1, false)]
        [TestCase(2, false)]
        [TestCase(3, false)]
        public async Task HybridSendFinalizesTheDraftOnlyOnceAfterEverySelectedRouteSucceeds(int outcome, bool smtpOwnsDraft)
        {
            var sends = new int[2];
            var deletes = new int[2];
            var failure = new IOException("A selected publication route failed.");
            using var fixture = new CoreMailboxFixture(mailboxFactory: account =>
            {
                int route = account.Email.IsHybrid ? 1 : 0;
                var mailbox = new Mock<IMailBox>();
                mailbox.Setup(x => x.GetFoldersStructureAsync(It.IsAny<CancellationToken>())).ReturnsAsync(account.FoldersStructure);
                mailbox.Setup(x => x.GetDefaultInboxFolderAsync(It.IsAny<CancellationToken>())).ReturnsAsync(account.DefaultInboxFolder);
                mailbox.Setup(x => x.GetMessagesAsync(It.IsAny<Folder>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<Message>());
                mailbox.Setup(x => x.GetLaterMessagesAsync(It.IsAny<Folder>(), It.IsAny<int>(), It.IsAny<Message>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<Message>());
                mailbox.Setup(x => x.SendMessageAsync(It.IsAny<Message>(), It.IsAny<CancellationToken>())).Returns(() =>
                {
                    Interlocked.Increment(ref sends[route]);
                    return (outcome == 1 && route == 0) || (outcome == 2 && route == 1)
                        ? Task.FromException(failure)
                        : Task.CompletedTask;
                });
                mailbox.Setup(x => x.DeleteMessagesAsync(It.IsAny<IReadOnlyList<uint>>(), It.IsAny<Folder>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                    .Returns(() =>
                    {
                        Interlocked.Increment(ref deletes[route]);
                        return Task.CompletedTask;
                    });
                return mailbox.Object;
            });
            fixture.Storage.Setup(x => x.DeleteMessagesAsync(It.IsAny<EmailAddress>(), It.IsAny<string>(), It.IsAny<IEnumerable<uint>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .Returns(fixture.Native.DeleteMessagesAsync);
            var smtp = CreateAccount("hybrid-publication");
            var hybrid = CreateAccount("hybrid-publication");
            hybrid.Email = smtp.Email.MakeHybrid("abcdefghijkmnpqrstuvwxyz23456789abcdefghijkmnpqrstuvw");
            hybrid.Type = MailBoxType.Hybrid;
            var owner = smtpOwnsDraft ? smtp : hybrid;
            var drafts = new Folder("Drafts", FolderAttributes.Draft) { Account = owner };
            owner.FoldersStructure.Add(drafts);
            await fixture.InitializeAsync(smtp, hybrid).ConfigureAwait(false);
            await Task.WhenAll(Scheduler(fixture.Core, smtp).GetActionTask(), Scheduler(fixture.Core, hybrid).GetActionTask()).WaitAsync(TestTimeout).ConfigureAwait(false);
            var saved = new Message
            {
                Id = 39,
                Folder = drafts,
                Subject = "Saved hybrid draft",
                TextBody = "Saved hybrid body"
            };
            await fixture.Native.AddMessageAsync(owner.Email, saved).WaitAsync(TestTimeout).ConfigureAwait(false);
            var outgoing = new Message
            {
                Id = saved.Id,
                Folder = drafts,
                Subject = saved.Subject,
                TextBody = saved.TextBody
            };
            outgoing.From.Add(hybrid.Email);
            if (outcome != 3)
            {
                outgoing.To.Add(new EmailAddress("recipient@example.test"));
                outgoing.To.Add(new EmailAddress("recipient@eppie"));
            }
            if (outcome == 1 || outcome == 2)
            {
                Assert.That(await Assert.ThrowsAsync<IOException>(() => fixture.Core.SendMessageAsync(outgoing, false, false, CancellationToken.None).WaitAsync(TestTimeout)).ConfigureAwait(false), Is.SameAs(failure));
            }
            else
            {
                await fixture.Core.SendMessageAsync(outgoing, false, false, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
            }
            Assert.That(sends, Is.EqualTo(outcome == 3 ? new[] { 0, 0 } : new[] { 1, 1 }));
            Assert.That(deletes, Is.EqualTo(outcome == 0 ? (smtpOwnsDraft ? new[] { 1, 0 } : new[] { 0, 1 }) : new[] { 0, 0 }));
            Assert.That(await fixture.Native.IsMessageExistAsync(owner.Email, "Drafts", saved.Id).WaitAsync(TestTimeout).ConfigureAwait(false), Is.EqualTo(outcome != 0));
            if (outcome != 0)
            {
                Assert.That((await fixture.Native.GetMessageAsync(owner.Email, "Drafts", saved.Id).WaitAsync(TestTimeout).ConfigureAwait(false)).TextBody, Is.EqualTo("Saved hybrid body"));
            }
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        [TestCase(4)]
        public async Task StaleDraftCannotBeSentOrDeletedFromAReplacementAccount(int operation)
        {
            using var fixture = new CoreMailboxFixture();
            fixture.Storage.Setup(x => x.DeleteMessagesAsync(It.IsAny<EmailAddress>(), It.IsAny<string>(), It.IsAny<IEnumerable<uint>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .Returns(fixture.Native.DeleteMessagesAsync);
            var original = CreateAccount("stale-draft-command");
            var oldFolder = new Folder("Drafts", FolderAttributes.Draft) { Account = original };
            original.FoldersStructure.Add(oldFolder);
            await fixture.InitializeAndWaitAsync(original).ConfigureAwait(false);
            var stale = new Message
            {
                Id = 39,
                Folder = oldFolder,
                Subject = "Old draft",
                TextBody = "Old body"
            };
            stale.From.Add(original.Email);
            Assert.That(stale.Pk, Is.Zero, "The application copies only the saved draft UID and folder.");
            await fixture.Core.DeleteAccountAsync(original, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
            var current = CreateAccount("stale-draft-command");
            var drafts = new Folder("Drafts", FolderAttributes.Draft) { Account = current };
            current.FoldersStructure.Add(drafts);
            fixture.Mailbox.Setup(x => x.GetFoldersStructureAsync(It.IsAny<CancellationToken>())).ReturnsAsync(current.FoldersStructure);
            fixture.Mailbox.Setup(x => x.GetDefaultInboxFolderAsync(It.IsAny<CancellationToken>())).ReturnsAsync(current.DefaultInboxFolder);
            await fixture.Core.AddAccountAsync(current).WaitAsync(TestTimeout).ConfigureAwait(false);
            await Scheduler(fixture.Core, current).GetActionTask().WaitAsync(TestTimeout).ConfigureAwait(false);
            var saved = new Message
            {
                Id = stale.Id,
                Folder = drafts,
                Subject = "Current draft",
                TextBody = "Current body"
            };
            var neighbor = new Message
            {
                Id = 40,
                Folder = drafts,
                Subject = "Neighbor draft",
                TextBody = "Neighbor body"
            };
            await fixture.Native.AddMessageAsync(current.Email, saved).WaitAsync(TestTimeout).ConfigureAwait(false);
            await fixture.Native.AddMessageAsync(current.Email, neighbor).WaitAsync(TestTimeout).ConfigureAwait(false);
            var service = await fixture.Core.GetAccountServiceAsync(current.Email, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
            Task CommandAsync()
            {
                switch (operation)
                {
                    case 0: return fixture.Core.SendMessageAsync(stale, false, false, CancellationToken.None);
                    case 1: return service.SendMessageAsync(stale, false, false);
                    case 2: return service.DeleteMessageAsync(stale);
                    case 3: return service.PermanentDeleteMessageAsync(stale);
                    default: return service.DeleteMessagesAsync(drafts, new[] { neighbor, stale });
                }
            }
            await Assert.ThrowsAsync<AccountIsNotExistInDatabaseException>(() => CommandAsync().WaitAsync(TestTimeout)).ConfigureAwait(false);
            fixture.Mailbox.Verify(x => x.SendMessageAsync(It.IsAny<Message>(), It.IsAny<CancellationToken>()), Times.Never);
            fixture.Mailbox.Verify(x => x.DeleteMessagesAsync(It.IsAny<IReadOnlyList<uint>>(), It.IsAny<Folder>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
            var retained = await fixture.Native.GetMessageAsync(current.Email, "Drafts", saved.Id).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(retained.Subject, Is.EqualTo("Current draft"));
            Assert.That(retained.TextBody, Is.EqualTo("Current body"));
            Assert.That((await fixture.Native.GetMessageAsync(current.Email, "Drafts", neighbor.Id).WaitAsync(TestTimeout).ConfigureAwait(false)).TextBody, Is.EqualTo("Neighbor body"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task NewMessageDoesNotRequireADraftFolder(bool direct)
        {
            using var fixture = new CoreMailboxFixture();
            var account = CreateAccount("new-message");
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var message = new Message
            {
                Subject = "New message",
                TextBody = "New body"
            };
            message.From.Add(account.Email);
            message.To.Add(new EmailAddress("recipient@example.test"));
            var service = await fixture.Core.GetAccountServiceAsync(account.Email, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
            await (direct ? service.SendMessageAsync(message, false, false) : fixture.Core.SendMessageAsync(message, false, false, CancellationToken.None)).WaitAsync(TestTimeout).ConfigureAwait(false);
            fixture.Mailbox.Verify(x => x.SendMessageAsync(It.IsAny<Message>(), It.IsAny<CancellationToken>()), Times.Once);
            fixture.Mailbox.Verify(x => x.DeleteMessagesAsync(It.IsAny<IReadOnlyList<uint>>(), It.IsAny<Folder>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task StaleDraftCannotUpdateAReplacementAccount(bool direct)
        {
            using var fixture = new CoreMailboxFixture();
            fixture.Storage.Setup(x => x.GetMessageAsync(It.IsAny<EmailAddress>(), It.IsAny<string>(), It.IsAny<uint>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .Returns((EmailAddress email, string folder, uint id, bool fast, CancellationToken token) => fixture.Native.GetMessageAsync(email, folder, id, fast, token));
            fixture.Storage.Setup(x => x.UpdateMessageAsync(It.IsAny<EmailAddress>(), It.IsAny<Message>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .Returns(fixture.Native.UpdateMessageAsync);
            var original = CreateAccount("draft-owner");
            var oldFolder = new Folder("Drafts", FolderAttributes.Draft) { Account = original };
            original.FoldersStructure.Add(oldFolder);
            await fixture.InitializeAndWaitAsync(original).ConfigureAwait(false);
            var oldDraft = new Message
            {
                Id = 39,
                Folder = oldFolder,
                Subject = "Old draft",
                TextBody = "Old draft body"
            };
            oldDraft.From.Add(original.Email);
            await fixture.Native.AddMessageAsync(original.Email, oldDraft).WaitAsync(TestTimeout).ConfigureAwait(false);
            await fixture.Core.DeleteAccountAsync(original, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
            var current = CreateAccount("draft-owner");
            var currentFolder = new Folder("Drafts", FolderAttributes.Draft) { Account = current };
            current.FoldersStructure.Add(currentFolder);
            fixture.Mailbox.Setup(x => x.GetFoldersStructureAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => current.FoldersStructure);
            fixture.Mailbox.Setup(x => x.GetDefaultInboxFolderAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => current.DefaultInboxFolder);
            fixture.Mailbox.Setup(x => x.ReplaceDraftMessageAsync(It.IsAny<uint>(), It.IsAny<Message>(), It.IsAny<CancellationToken>()))
                .Returns((uint id, Message message, CancellationToken token) => Task.FromResult(message.ShallowCopy()));
            await fixture.Core.AddAccountAsync(current).WaitAsync(TestTimeout).ConfigureAwait(false);
            await Scheduler(fixture.Core, current).GetActionTask().WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(current.Id, Is.Not.EqualTo(original.Id));
            var currentDraft = new Message
            {
                Id = oldDraft.Id,
                Folder = currentFolder,
                Subject = "New draft",
                TextBody = "New draft body"
            };
            currentDraft.From.Add(current.Email);
            await fixture.Native.AddMessageAsync(current.Email, currentDraft).WaitAsync(TestTimeout).ConfigureAwait(false);
            var service = await fixture.Core.GetAccountServiceAsync(current.Email, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
            Task<Message> SaveAsync(Message message) => direct
                ? service.UpdateDraftMessageAsync(message.Id, message)
                : fixture.Core.UpdateDraftMessageAsync(message.Id, message, CancellationToken.None);
            await Assert.ThrowsAsync<AccountIsNotExistInDatabaseException>(() => SaveAsync(oldDraft).WaitAsync(TestTimeout)).ConfigureAwait(false);
            var unowned = oldDraft.ShallowCopy();
            unowned.Folder = new Folder("Drafts", FolderAttributes.Draft)
            {
                Account = current,
                AccountId = 0
            };
            await Assert.ThrowsAsync<AccountIsNotExistInDatabaseException>(() => SaveAsync(unowned).WaitAsync(TestTimeout)).ConfigureAwait(false);
            fixture.Mailbox.Verify(x => x.ReplaceDraftMessageAsync(It.IsAny<uint>(), It.IsAny<Message>(), It.IsAny<CancellationToken>()), Times.Never);
            var saved = await fixture.Native.GetMessageAsync(current.Email, "Drafts", currentDraft.Id).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(saved.Subject, Is.EqualTo("New draft"));
            Assert.That(saved.TextBody, Is.EqualTo("New draft body"));
            saved.TextBody = "Edited draft body";
            await SaveAsync(saved).WaitAsync(TestTimeout).ConfigureAwait(false);
            fixture.Mailbox.Verify(x => x.ReplaceDraftMessageAsync(It.IsAny<uint>(), It.IsAny<Message>(), It.IsAny<CancellationToken>()), Times.Once);
            Assert.That((await fixture.Native.GetMessageAsync(current.Email, "Drafts", currentDraft.Id).WaitAsync(TestTimeout).ConfigureAwait(false)).TextBody,
                Is.EqualTo("Edited draft body"));
            Assert.That((await fixture.Native.GetAccountAsync(current.Email).WaitAsync(TestTimeout).ConfigureAwait(false)).FoldersStructure.Any(folder => folder.FullName == "Drafts"), Is.True);
        }
    }
}
