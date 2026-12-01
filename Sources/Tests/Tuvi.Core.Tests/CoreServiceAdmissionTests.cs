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
using System.IO;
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
    public class CoreServiceAdmissionTests
    {
        [Test]
        public async Task ReplacementBeforeAdmissionRunsTheCommandOnTheCurrentMailboxOnce()
        {
            var selected = Signal();
            using var release = new ManualResetEventSlim(false);
            int created = 0;
            var calls = new int[3];
            using var fixture = new CoreMailboxFixture(mailboxFactory: account =>
            {
                int number = Interlocked.Increment(ref created) - 1;
                var mailbox = CreateMailbox(account);
                mailbox.Setup(x => x.CreateFolderAsync("Projects", It.IsAny<CancellationToken>())).Returns(() =>
                {
                    Interlocked.Increment(ref calls[number]);
                    return Task.FromResult(new Folder("Projects", FolderAttributes.None));
                });
                if (number == 0)
                {
                    mailbox.Setup(x => x.Dispose()).Callback(() =>
                    {
                        selected.TrySetResult(true);
                        if (!release.Wait(TestTimeout))
                        {
                            throw new TimeoutException("The retired mailbox was not released.");
                        }
                    });
                }
                return mailbox.Object;
            });
            var account = CreateAccount("admission");
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var middle = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            middle.OutgoingServerAddress = "middle.example.test";
            await fixture.Native.UpdateAccountAsync(middle).WaitAsync(TestTimeout).ConfigureAwait(false);
            Task<Folder> command = Task.Run(() => fixture.Core.CreateFolderAsync(account.Email, "Projects"));
            try
            {
                await selected.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                var current = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
                current.OutgoingServerAddress = "current.example.test";
                await fixture.Core.UpdateAccountAsync(current, OAuthUpdateMode.PreserveCurrent).WaitAsync(TestTimeout).ConfigureAwait(false);
                release.Set();
                Assert.That((await command.WaitAsync(TestTimeout).ConfigureAwait(false)).FullName, Is.EqualTo("Projects"));
                Assert.That(calls, Is.EqualTo(new[] { 0, 0, 1 }));
            }
            finally
            {
                release.Set();
                try
                {
                    await command.WaitAsync(TestTimeout).ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ReplacementAfterAdmissionPreservesTheCommandsSingleOutcome(bool failCommand)
        {
            var entered = Signal();
            var release = Signal();
            int created = 0;
            int disposed = 0;
            var calls = new int[2];
            var failure = new IOException("The accepted folder command failed.");
            using var fixture = new CoreMailboxFixture(mailboxFactory: account =>
            {
                int number = Interlocked.Increment(ref created) - 1;
                var mailbox = CreateMailbox(account);
                mailbox.Setup(x => x.CreateFolderAsync("Projects", It.IsAny<CancellationToken>())).Returns(async () =>
                {
                    Interlocked.Increment(ref calls[number]);
                    entered.TrySetResult(true);
                    await release.Task.ConfigureAwait(false);
                    if (failCommand)
                    {
                        throw failure;
                    }
                    return new Folder("Projects", FolderAttributes.None);
                });
                if (number == 0)
                {
                    mailbox.Setup(x => x.Dispose()).Callback(() => Interlocked.Increment(ref disposed));
                }
                return mailbox.Object;
            });
            var account = CreateAccount("accepted-command");
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            Task<Folder> command = fixture.Core.CreateFolderAsync(account.Email, "Projects");
            try
            {
                await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                var current = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
                current.OutgoingServerAddress = "current.example.test";
                await fixture.Core.UpdateAccountAsync(current, OAuthUpdateMode.PreserveCurrent).WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(disposed, Is.Zero);
                release.TrySetResult(true);
                if (failCommand)
                {
                    Assert.That(await Assert.ThrowsAsync<IOException>(() => command.WaitAsync(TestTimeout)).ConfigureAwait(false), Is.SameAs(failure));
                }
                else
                {
                    Assert.That((await command.WaitAsync(TestTimeout).ConfigureAwait(false)).FullName, Is.EqualTo("Projects"));
                }
                Assert.That(calls, Is.EqualTo(new[] { 1, 0 }));
            }
            finally
            {
                release.TrySetResult(true);
                try
                {
                    await command.WaitAsync(TestTimeout).ConfigureAwait(false);
                }
                catch (IOException ex) when (ReferenceEquals(ex, failure))
                {
                }
            }
        }

        [Test]
        public async Task AStaleAccountCannotCreateADraftInItsReplacement()
        {
            int appends = 0;
            using var fixture = new CoreMailboxFixture(mailboxFactory: account =>
            {
                var mailbox = CreateMailbox(account);
                mailbox.Setup(x => x.AppendDraftMessageAsync(It.IsAny<Message>(), It.IsAny<CancellationToken>()))
                    .Returns((Message message, CancellationToken token) =>
                    {
                        Interlocked.Increment(ref appends);
                        return Task.FromResult(message);
                    });
                return mailbox.Object;
            });
            var original = CreateAccount("draft-admission");
            original.FoldersStructure.Add(new Folder("Drafts", FolderAttributes.Draft) { Account = original });
            await fixture.InitializeAndWaitAsync(original).ConfigureAwait(false);
            await fixture.Core.DeleteAccountAsync(original, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
            var current = CreateAccount("draft-admission");
            current.FoldersStructure.Add(new Folder("Drafts", FolderAttributes.Draft) { Account = current });
            await fixture.Core.AddAccountAsync(current).WaitAsync(TestTimeout).ConfigureAwait(false);
            await Scheduler(fixture.Core, current).GetActionTask().WaitAsync(TestTimeout).ConfigureAwait(false);
            await Assert.ThrowsAsync<AccountIsNotExistInDatabaseException>(() =>
                fixture.Core.CreateDraftMessageAsync(original, new Message(), CancellationToken.None).WaitAsync(TestTimeout)).ConfigureAwait(false);
            Assert.That(appends, Is.Zero);
            await fixture.Core.CreateDraftMessageAsync(current, new Message(), CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(appends, Is.EqualTo(1));
        }

        private static Mock<IMailBox> CreateMailbox(Account account)
        {
            var mailbox = new Mock<IMailBox>();
            mailbox.Setup(x => x.GetFoldersStructureAsync(It.IsAny<CancellationToken>())).ReturnsAsync(account.FoldersStructure);
            mailbox.Setup(x => x.GetDefaultInboxFolderAsync(It.IsAny<CancellationToken>())).ReturnsAsync(account.DefaultInboxFolder);
            mailbox.Setup(x => x.GetMessagesAsync(It.IsAny<Folder>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<Message>());
            mailbox.Setup(x => x.GetLaterMessagesAsync(It.IsAny<Folder>(), It.IsAny<int>(), It.IsAny<Message>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<Message>());
            return mailbox;
        }
    }
}
