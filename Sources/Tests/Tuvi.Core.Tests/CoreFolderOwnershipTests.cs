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

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Tuvi.Core.Entities;
using Tuvi.Core.Tests.Infrastructure;
using static Tuvi.Core.Tests.Infrastructure.CoreTestSupport;

namespace Tuvi.Core.Tests
{
    [NonParallelizable]
    public class CoreFolderOwnershipTests
    {
        [TestCase(false)]
        [TestCase(true)]
        public async Task OldFoldersCannotDeleteOrRenameFoldersOfAReplacementAccount(bool rename)
        {
            using var fixture = new CoreMailboxFixture();
            fixture.Storage.Setup(x => x.UpdateFolderPathAsync(It.IsAny<EmailAddress>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(fixture.Native.UpdateFolderPathAsync);
            var original = CreateAccount("folder-owner");
            var stale = new Folder("Projects", FolderAttributes.None) { Account = original };
            original.FoldersStructure.Add(stale);
            await fixture.InitializeAndWaitAsync(original).ConfigureAwait(false);
            await fixture.Core.DeleteAccountAsync(original, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
            var current = CreateAccount("folder-owner");
            var projects = new Folder("Projects", FolderAttributes.None) { Account = current };
            current.FoldersStructure.Add(projects);
            var remote = new List<Folder>(current.FoldersStructure);
            fixture.Mailbox.Setup(x => x.GetFoldersStructureAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => remote.ToList());
            fixture.Mailbox.Setup(x => x.GetDefaultInboxFolderAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => current.DefaultInboxFolder);
            fixture.Mailbox.Setup(x => x.DeleteFolderAsync(It.IsAny<Folder>(), It.IsAny<CancellationToken>()))
                .Returns((Folder folder, CancellationToken token) =>
                {
                    remote.RemoveAll(item => item.FullName == folder.FullName);
                    return Task.CompletedTask;
                });
            fixture.Mailbox.Setup(x => x.RenameFolderAsync(It.IsAny<Folder>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns((Folder folder, string name, CancellationToken token) =>
                {
                    var result = new Folder(name, FolderAttributes.None)
                    {
                        Account = current,
                        Id = projects.Id
                    };
                    remote.RemoveAll(item => item.FullName == folder.FullName);
                    remote.Add(result);
                    return Task.FromResult(result);
                });
            await fixture.Core.AddAccountAsync(current).WaitAsync(TestTimeout).ConfigureAwait(false);
            await Scheduler(fixture.Core, current).GetActionTask().WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(current.Id, Is.Not.EqualTo(original.Id));
            var message = new Message
            {
                Id = 19,
                Folder = projects,
                Subject = "Current project",
                TextBody = "Current project body"
            };
            await fixture.Native.AddMessageAsync(current.Email, message).WaitAsync(TestTimeout).ConfigureAwait(false);
            int deleted = 0;
            int renamed = 0;
            fixture.Core.FolderDeleted += (_, _) => ++deleted;
            fixture.Core.FolderRenamed += (_, _) => ++renamed;
            Task CommandAsync(Folder folder) => rename
                ? fixture.Core.RenameFolderAsync(current.Email, folder, "Renamed")
                : fixture.Core.DeleteFolderAsync(current.Email, folder);
            await Assert.ThrowsAsync<AccountIsNotExistInDatabaseException>(() => CommandAsync(stale).WaitAsync(TestTimeout)).ConfigureAwait(false);
            fixture.Mailbox.Verify(x => x.DeleteFolderAsync(It.IsAny<Folder>(), It.IsAny<CancellationToken>()), Times.Never);
            fixture.Mailbox.Verify(x => x.RenameFolderAsync(It.IsAny<Folder>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
            Assert.That(deleted, Is.Zero);
            Assert.That(renamed, Is.Zero);
            var saved = await fixture.Native.GetAccountAsync(current.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(saved.FoldersStructure.Any(folder => folder.FullName == "Projects"), Is.True);
            var retained = await fixture.Native.GetMessageAsync(current.Email, "Projects", message.Id).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(retained.Subject, Is.EqualTo("Current project"));
            Assert.That(retained.TextBody, Is.EqualTo("Current project body"));
            var fresh = new Folder("Projects", FolderAttributes.None) { Account = current };
            Assert.That(fresh.Id, Is.Zero);
            await CommandAsync(fresh).WaitAsync(TestTimeout).ConfigureAwait(false);
            if (rename)
            {
                fixture.Mailbox.Verify(x => x.RenameFolderAsync(It.IsAny<Folder>(), "Renamed", It.IsAny<CancellationToken>()), Times.Once);
                Assert.That(renamed, Is.EqualTo(1));
                Assert.That(deleted, Is.Zero);
                Assert.That((await fixture.Native.GetMessageAsync(current.Email, "Renamed", message.Id).WaitAsync(TestTimeout).ConfigureAwait(false)).TextBody,
                    Is.EqualTo("Current project body"));
            }
            else
            {
                fixture.Mailbox.Verify(x => x.DeleteFolderAsync(It.IsAny<Folder>(), It.IsAny<CancellationToken>()), Times.Once);
                fixture.Storage.Verify(x => x.DeleteFolderAsync(It.Is<Account>(account => account.Id == current.Id), "Projects", It.IsAny<CancellationToken>()), Times.Once);
                Assert.That(deleted, Is.EqualTo(1));
                Assert.That(renamed, Is.Zero);
            }
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public async Task FolderCommandsRejectForeignOrMissingOwnersBeforeCallingTheMailbox(bool rename, bool unowned)
        {
            using var fixture = new CoreMailboxFixture();
            var account = CreateAccount("direct-folder-owner");
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var service = await fixture.Core.GetAccountServiceAsync(account.Email, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
            var folder = new Folder("Projects", FolderAttributes.None)
            {
                Account = account,
                AccountId = unowned ? 0 : account.Id + 1
            };
            Task DirectAsync() => rename ? service.RenameFolderAsync(folder, "Renamed") : service.DeleteFolderAsync(folder);
            Task CoreAsync() => rename ? fixture.Core.RenameFolderAsync(account.Email, folder, "Renamed") : fixture.Core.DeleteFolderAsync(account.Email, folder);
            await Assert.ThrowsAsync<AccountIsNotExistInDatabaseException>(() => DirectAsync().WaitAsync(TestTimeout)).ConfigureAwait(false);
            await Assert.ThrowsAsync<AccountIsNotExistInDatabaseException>(() => CoreAsync().WaitAsync(TestTimeout)).ConfigureAwait(false);
            fixture.Mailbox.Verify(x => x.DeleteFolderAsync(It.IsAny<Folder>(), It.IsAny<CancellationToken>()), Times.Never);
            fixture.Mailbox.Verify(x => x.RenameFolderAsync(It.IsAny<Folder>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }
    }
}
