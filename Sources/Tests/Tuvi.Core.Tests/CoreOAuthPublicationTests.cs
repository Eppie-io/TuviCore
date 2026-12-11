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
using Tuvi.Core.Impl.CredentialsManagement;
using Tuvi.Core.Mail;
using Tuvi.Core.Tests.Infrastructure;
using static Tuvi.Core.Tests.Infrastructure.CoreTestSupport;

namespace Tuvi.Core.Tests
{
    [NonParallelizable]
    public class CoreOAuthPublicationTests
    {
        [Test]
        public async Task PreservingOAuthRejectsTheWholeBasicRequestBeforeStoppingAnActiveCheck()
        {
            var refresher = Refresher("original", "current-access", "original");
            using var fixture = new CoreMailboxFixture(credentialsFactory: storage => CredentialsManagerCreator.GetCredentialsProvider(storage, refresher.Object));
            var entered = Signal();
            var release = Signal();
            int reads = 0;
            int notifications = 0;
            fixture.Receive = async (_, _) =>
            {
                if (Interlocked.Increment(ref reads) == 2)
                {
                    entered.TrySetResult(true);
                    await release.Task.ConfigureAwait(false);
                }
                return Array.Empty<Message>();
            };
            fixture.Core.AccountUpdated += (_, _) => Interlocked.Increment(ref notifications);
            var account = OAuthAccount("reject-basic-form");
            account.MessageFooter = "Original signature";
            account.IncomingServerAddress = "original.example.test";
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var service = await fixture.Core.GetAccountServiceAsync(account.Email, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
            var original = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            var request = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            request.AuthData = new BasicAuthData { Password = "Stale form password" };
            request.MessageFooter = "Must not be written";
            request.IncomingServerAddress = "rejected.example.test";
            fixture.Storage.Setup(x => x.GetAccountAsync(account.Email, It.IsAny<CancellationToken>())).ReturnsAsync(original);
            Task checking = fixture.Core.CheckForNewInboxMessagesAsync();
            Task updating = Task.CompletedTask;
            try
            {
                await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                updating = fixture.Core.UpdateAccountAsync(request, OAuthUpdateMode.PreserveCurrent);
                Assert.That(updating.IsCompleted, Is.True, "The conflicting form must be rejected before the held check is released.");
                var error = await Assert.ThrowsAsync<ArgumentException>(() => updating.WaitAsync(TestTimeout)).ConfigureAwait(false);
                Assert.That(error.ParamName, Is.EqualTo("account"));
                fixture.Storage.Verify(x => x.UpdateAccountAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()), Times.Never);
                fixture.Storage.Verify(x => x.UpdateAccountAuthAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()), Times.Never);
                Assert.That(notifications, Is.Zero);
                release.TrySetResult(true);
                await checking.WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(await fixture.Core.GetAccountServiceAsync(account.Email, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false), Is.SameAs(service));
                int before = Volatile.Read(ref reads);
                await fixture.Core.CheckForNewInboxMessagesAsync().WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(Volatile.Read(ref reads), Is.EqualTo(before + 1));
                fixture.Mailbox.Verify(x => x.Dispose(), Times.Never);
                Assert.That(await AccessTokenAsync(fixture.Core.CredentialsManager.CreateIncomingCredentialsProvider(original)).ConfigureAwait(false), Is.EqualTo("current-access"));
                fixture.Core.Dispose();
                using var reopened = Tuvi.Core.DataStorage.Impl.DataStorageProvider.GetDataStorage(fixture.FilePath);
                await reopened.OpenAsync("account-removal").WaitAsync(TestTimeout).ConfigureAwait(false);
                var saved = await reopened.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(saved.AuthData, Is.TypeOf<OAuth2Data>());
                Assert.That(((OAuth2Data)saved.AuthData).RefreshToken, Is.EqualTo("original"));
                Assert.That(saved.MessageFooter, Is.EqualTo("Original signature"));
                Assert.That(saved.IncomingServerAddress, Is.EqualTo("original.example.test"));
            }
            finally
            {
                release.TrySetResult(true);
                await checking.WaitAsync(TestTimeout).ConfigureAwait(false);
                try
                {
                    await updating.WaitAsync(TestTimeout).ConfigureAwait(false);
                }
                catch (ArgumentException error) when (error.ParamName == "account")
                {
                }
            }
        }

        [Test]
        public async Task QueuedBasicFormIsRejectedAfterANewOAuthLoginCommits()
        {
            var writing = Signal();
            var release = Signal();
            using var fixture = new CoreMailboxFixture(credentialsFactory: storage =>
                CredentialsManagerCreator.GetCredentialsProvider(storage, new Mock<ITokenRefresher>(MockBehavior.Strict).Object));
            var account = CreateAccount("queued-basic-form");
            account.IncomingServerAddress = "accepted.example.test";
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var original = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            var login = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            login.AuthData = new OAuth2Data
            {
                AuthAssistantId = "test-provider",
                RefreshToken = "accepted-login"
            };
            login.MessageFooter = "Accepted OAuth signature";
            var stale = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            stale.AuthData = new BasicAuthData { Password = "Stale form password" };
            stale.MessageFooter = "Rejected stale signature";
            stale.IncomingServerAddress = "rejected.example.test";
            int committed = 0;
            int oldReads = 0;
            int notifications = 0;
            fixture.Core.AccountUpdated += (_, _) => Interlocked.Increment(ref notifications);
            fixture.Storage.Setup(x => x.GetAccountAsync(account.Email, It.IsAny<CancellationToken>()))
                .Returns((EmailAddress email, CancellationToken token) =>
                {
                    if (Volatile.Read(ref committed) == 0)
                    {
                        Interlocked.Increment(ref oldReads);
                        return Task.FromResult(original);
                    }
                    return fixture.Native.GetAccountAsync(email, token);
                });
            fixture.Storage.Setup(x => x.UpdateAccountAuthAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()))
                .Returns(async (Account value, CancellationToken token) =>
                {
                    writing.TrySetResult(true);
                    await release.Task.ConfigureAwait(false);
                    await fixture.Native.UpdateAccountAuthAsync(value, token).ConfigureAwait(false);
                    Volatile.Write(ref committed, 1);
                });
            Task accepting = fixture.Core.UpdateAccountAsync(login, OAuthUpdateMode.AcceptNewLogin);
            Task updating = Task.CompletedTask;
            try
            {
                await writing.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                updating = fixture.Core.UpdateAccountAsync(stale, OAuthUpdateMode.PreserveCurrent);
                Assert.That(updating.IsCompleted, Is.False);
                Assert.That(oldReads, Is.EqualTo(3), "The stale form reads Basic settings before joining the accepted update.");
                release.TrySetResult(true);
                await accepting.WaitAsync(TestTimeout).ConfigureAwait(false);
                var error = await Assert.ThrowsAsync<ArgumentException>(() => updating.WaitAsync(TestTimeout)).ConfigureAwait(false);
                Assert.That(error.ParamName, Is.EqualTo("account"));
                fixture.Storage.Verify(x => x.UpdateAccountAuthAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()), Times.Once);
                fixture.Storage.Verify(x => x.UpdateAccountAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()), Times.Never);
                Assert.That(notifications, Is.EqualTo(1));
                var saved = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(saved.AuthData, Is.TypeOf<OAuth2Data>());
                Assert.That(((OAuth2Data)saved.AuthData).RefreshToken, Is.EqualTo("accepted-login"));
                Assert.That(saved.MessageFooter, Is.EqualTo("Accepted OAuth signature"));
                Assert.That(saved.IncomingServerAddress, Is.EqualTo("accepted.example.test"));
            }
            finally
            {
                release.TrySetResult(true);
                await accepting.WaitAsync(TestTimeout).ConfigureAwait(false);
                try
                {
                    await updating.WaitAsync(TestTimeout).ConfigureAwait(false);
                }
                catch (ArgumentException error) when (error.ParamName == "account")
                {
                }
            }
        }

        [Test]
        public async Task BackupCanReplaceSavedOAuthWithArchivedBasicCredentials()
        {
            using var fixture = new CoreMailboxFixture();
            var account = OAuthAccount("restore-basic-archive");
            account.MessageFooter = "Original OAuth signature";
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var archive = CreateAccount("restore-basic-archive");
            archive.Id = 42;
            archive.AuthData = new BasicAuthData { Password = "Archived password" };
            archive.MessageFooter = "Archived Basic signature";
            await fixture.RestoreAccountFromBackupAsync(archive).WaitAsync(TestTimeout).ConfigureAwait(false);
            var saved = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(saved.Id, Is.EqualTo(account.Id));
            Assert.That(saved.AuthData, Is.TypeOf<BasicAuthData>());
            Assert.That(((BasicAuthData)saved.AuthData).Password, Is.EqualTo("Archived password"));
            Assert.That(saved.MessageFooter, Is.EqualTo("Archived Basic signature"));
        }

        [Test]
        public async Task PreservingSettingsDoesNotAcceptASeparatelyValidatedLogin()
        {
            var refresher = Refresher("candidate-c", "validated-access", "candidate-d");
            refresher.Setup(x => x.RefreshTokenAsync("test-provider", "current-b", It.IsAny<CancellationToken>()))
                .ReturnsAsync(Token("current-access", "current-b"));
            using var fixture = new CoreMailboxFixture(credentialsFactory: storage => CredentialsManagerCreator.GetCredentialsProvider(storage, refresher.Object));
            var account = OAuthAccount("explicit-preserve");
            ((OAuth2Data)account.AuthData).RefreshToken = "current-b";
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var form = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            ((OAuth2Data)form.AuthData).RefreshToken = "candidate-c";
            Assert.That(await AccessTokenAsync(fixture.Core.CredentialsManager.CreateIncomingCredentialsProvider(form)).ConfigureAwait(false), Is.EqualTo("validated-access"));
            form.MessageFooter = "Saved settings without accepting login";
            await fixture.Core.UpdateAccountAsync(form, OAuthUpdateMode.PreserveCurrent).WaitAsync(TestTimeout).ConfigureAwait(false);
            var stored = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(stored.MessageFooter, Is.EqualTo(form.MessageFooter));
            Assert.That(((OAuth2Data)stored.AuthData).RefreshToken, Is.EqualTo("current-b"));
            Assert.That(await AccessTokenAsync(fixture.Core.CredentialsManager.CreateIncomingCredentialsProvider(stored)).ConfigureAwait(false), Is.EqualTo("current-access"));
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        [TestCase(4)]
        [TestCase(5)]
        public async Task AcceptingLoginRejectsInvalidIdentityOrIncompleteDataBeforeWriting(int invalid)
        {
            using var fixture = new CoreMailboxFixture();
            var account = OAuthAccount("invalid-accept");
            account.MessageFooter = "Original signature";
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var request = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            request.MessageFooter = "Must not be written";
            request.AuthData = new OAuth2Data
            {
                AuthAssistantId = "test-provider",
                RefreshToken = "candidate-d"
            };
            if (invalid == 0)
            {
                request.Id = 0;
            }
            else if (invalid == 1)
            {
                await fixture.Core.DeleteAccountAsync(account, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
                var replacement = OAuthAccount("invalid-accept");
                replacement.MessageFooter = "Original signature";
                fixture.Mailbox.Setup(x => x.GetFoldersStructureAsync(It.IsAny<CancellationToken>())).ReturnsAsync(replacement.FoldersStructure);
                fixture.Mailbox.Setup(x => x.GetDefaultInboxFolderAsync(It.IsAny<CancellationToken>())).ReturnsAsync(replacement.DefaultInboxFolder);
                await fixture.Core.AddAccountAsync(replacement).WaitAsync(TestTimeout).ConfigureAwait(false);
                await Scheduler(fixture.Core, replacement).GetActionTask().WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(replacement.Id, Is.Not.EqualTo(request.Id));
            }
            else if (invalid == 2)
            {
                request.AuthData = null;
            }
            else if (invalid == 3)
            {
                request.AuthData = new BasicAuthData { Password = "wrong-authentication-type" };
            }
            else if (invalid == 4)
            {
                ((OAuth2Data)request.AuthData).AuthAssistantId = " ";
            }
            else
            {
                ((OAuth2Data)request.AuthData).RefreshToken = string.Empty;
            }
            if (invalid == 1)
            {
                await Assert.ThrowsAsync<AccountIsNotExistInDatabaseException>(() => fixture.Core.UpdateAccountAsync(request, OAuthUpdateMode.AcceptNewLogin).WaitAsync(TestTimeout)).ConfigureAwait(false);
            }
            else
            {
                await Assert.ThrowsAsync<ArgumentException>(() => fixture.Core.UpdateAccountAsync(request, OAuthUpdateMode.AcceptNewLogin).WaitAsync(TestTimeout)).ConfigureAwait(false);
            }
            fixture.Storage.Verify(x => x.UpdateAccountAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()), Times.Never);
            fixture.Storage.Verify(x => x.UpdateAccountAuthAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()), Times.Never);
            var saved = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(saved.MessageFooter, Is.EqualTo("Original signature"));
            Assert.That(((OAuth2Data)saved.AuthData).RefreshToken, Is.EqualTo("original"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task AcceptingLoginPersistsItsFinalTokenWithEitherCredentialsManager(bool externalManager)
        {
            var refresher = Refresher("candidate-c", "validated-access", "candidate-d");
            using var fixture = new CoreMailboxFixture(credentialsFactory: storage => externalManager
                ? new Mock<ICredentialsManager>().Object
                : CredentialsManagerCreator.GetCredentialsProvider(storage, refresher.Object));
            var account = OAuthAccount("explicit-accept");
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var login = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            if (!externalManager)
            {
                ((OAuth2Data)login.AuthData).RefreshToken = "candidate-c";
                Assert.That(await AccessTokenAsync(fixture.Core.CredentialsManager.CreateIncomingCredentialsProvider(login)).ConfigureAwait(false), Is.EqualTo("validated-access"));
            }
            var request = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            request.AuthData = new OAuth2Data
            {
                AuthAssistantId = "test-provider",
                RefreshToken = externalManager ? "candidate-d" : "candidate-c"
            };
            request.MessageFooter = "Accepted login signature";
            await fixture.Core.UpdateAccountAsync(request, OAuthUpdateMode.AcceptNewLogin).WaitAsync(TestTimeout).ConfigureAwait(false);
            fixture.Core.Dispose();
            using var reopened = Tuvi.Core.DataStorage.Impl.DataStorageProvider.GetDataStorage(fixture.FilePath);
            await reopened.OpenAsync("account-removal").WaitAsync(TestTimeout).ConfigureAwait(false);
            var saved = await reopened.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(saved.MessageFooter, Is.EqualTo("Accepted login signature"));
            Assert.That(((OAuth2Data)saved.AuthData).RefreshToken, Is.EqualTo("candidate-d"));
            var nextRefresher = Refresher("candidate-d", "next-access", "next-refresh");
            using var manager = CredentialsManagerCreator.GetCredentialsProvider(reopened, nextRefresher.Object);
            Assert.That(await AccessTokenAsync(manager.CreateIncomingCredentialsProvider(saved)).ConfigureAwait(false), Is.EqualTo("next-access"));
            nextRefresher.Verify(x => x.RefreshTokenAsync("test-provider", "candidate-d", It.IsAny<CancellationToken>()), Times.Once);
        }

        [Test]
        public async Task OldDatabaseReadCannotReplaceTheFirstPublishedService()
        {
            var entered = Signal();
            var release = Signal();
            var probes = new ConcurrentQueue<OAuthMailbox>();
            var refresher = Refresher("original", "rotated-access", "rotated");
            ICredentialsManager manager = null;
            using var fixture = new CoreMailboxFixture(
                mailboxFactory: account =>
                {
                    var probe = new OAuthMailbox(manager, account);
                    probes.Enqueue(probe);
                    return probe.Mailbox.Object;
                },
                credentialsFactory: storage => manager = CredentialsManagerCreator.GetCredentialsProvider(storage, refresher.Object));
            await fixture.InitializeAsync().ConfigureAwait(false);
            var account = OAuthAccount("stale-read");
            await fixture.Native.AddAccountAsync(account).WaitAsync(TestTimeout).ConfigureAwait(false);
            int reads = 0;
            fixture.Storage.Setup(x => x.GetAccountAsync(account.Email, It.IsAny<CancellationToken>()))
                .Returns(async (EmailAddress email, CancellationToken token) =>
                {
                    var stored = await fixture.Native.GetAccountAsync(email, token).ConfigureAwait(false);
                    if (Interlocked.Increment(ref reads) == 1)
                    {
                        entered.TrySetResult(true);
                        await release.Task.WaitAsync(TestTimeout, token).ConfigureAwait(false);
                    }
                    return stored;
                });
            Task<IAccountService> first = fixture.Core.GetAccountServiceAsync(account.Email, CancellationToken.None);
            try
            {
                await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                await RotateAsync(fixture, manager, account).ConfigureAwait(false);
                var current = await fixture.Core.GetAccountServiceAsync(account.Email, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
                release.TrySetResult(true);
                Assert.That(await first.WaitAsync(TestTimeout).ConfigureAwait(false), Is.SameAs(current));
                await current.ReceiveNewMessagesInFolderAsync(account.DefaultInboxFolder, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(probes.Count, Is.EqualTo(1));
                Assert.That(probes.TryPeek(out var published), Is.True);
                Assert.That(published.LastAccessToken, Is.EqualTo("rotated-access"));
                Assert.That(published.Disposals, Is.Zero);
            }
            finally
            {
                release.TrySetResult(true);
                await first.WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        [Test]
        public async Task DiscardedFactoryCannotResetThePublishedServicesRefreshToken()
        {
            var entered = Signal();
            using var release = new ManualResetEventSlim(false);
            var probes = new ConcurrentDictionary<int, OAuthMailbox>();
            var refresher = Refresher("original", "rotated-access", "rotated", TimeSpan.Zero);
            refresher.Setup(x => x.RefreshTokenAsync("test-provider", "rotated", It.IsAny<CancellationToken>()))
                .ReturnsAsync(Token("final-access", "final-refresh"));
            ICredentialsManager manager = null;
            int factories = 0;
            using var fixture = new CoreMailboxFixture(
                mailboxFactory: account =>
                {
                    int number = Interlocked.Increment(ref factories);
                    if (number == 1)
                    {
                        entered.TrySetResult(true);
                        if (!release.Wait(TestTimeout))
                        {
                            throw new TimeoutException("The old mailbox factory was not released.");
                        }
                    }
                    var probe = new OAuthMailbox(manager, account);
                    probes[number] = probe;
                    return probe.Mailbox.Object;
                },
                credentialsFactory: storage => manager = CredentialsManagerCreator.GetCredentialsProvider(storage, refresher.Object));
            await fixture.InitializeAsync().ConfigureAwait(false);
            var account = OAuthAccount("stale-factory");
            await fixture.Native.AddAccountAsync(account).WaitAsync(TestTimeout).ConfigureAwait(false);
            Task<IAccountService> first = Task.Run(() => fixture.Core.GetAccountServiceAsync(account.Email, CancellationToken.None));
            try
            {
                await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                await RotateAsync(fixture, manager, account).ConfigureAwait(false);
                var current = await fixture.Core.GetAccountServiceAsync(account.Email, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
                release.Set();
                Assert.That(await first.WaitAsync(TestTimeout).ConfigureAwait(false), Is.SameAs(current));
                Assert.That(probes[1].Disposals, Is.EqualTo(1));
                Assert.That(probes[2].Disposals, Is.Zero);
                await current.ReceiveNewMessagesInFolderAsync(account.DefaultInboxFolder, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(probes[2].LastAccessToken, Is.EqualTo("final-access"));
                Assert.That(((OAuth2Data)(await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false)).AuthData).RefreshToken,
                    Is.EqualTo("final-refresh"));
                refresher.Verify(x => x.RefreshTokenAsync("test-provider", "original", It.IsAny<CancellationToken>()), Times.Once);
                refresher.Verify(x => x.RefreshTokenAsync("test-provider", "rotated", It.IsAny<CancellationToken>()), Times.Once);
                Assert.That(factories, Is.EqualTo(2));
            }
            finally
            {
                release.Set();
                await first.WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ReauthorizationIsIsolatedUntilAcceptedAndLateSmtpUsesTheRotatedToken(bool acceptSameSnapshot)
        {
            var probes = new ConcurrentQueue<OAuthMailbox>();
            var refresher = Refresher("original", "original-access", "original-rotated");
            refresher.Setup(x => x.RefreshTokenAsync("test-provider", "new-login", It.IsAny<CancellationToken>()))
                .ReturnsAsync(Token("validation-access", "validated-refresh", acceptSameSnapshot ? TimeSpan.Zero : TimeSpan.FromHours(1)));
            refresher.Setup(x => x.RefreshTokenAsync("test-provider", "validated-refresh", It.IsAny<CancellationToken>()))
                .ReturnsAsync(Token("accepted-access", "accepted-refresh", TimeSpan.Zero));
            refresher.Setup(x => x.RefreshTokenAsync("test-provider", "accepted-refresh", It.IsAny<CancellationToken>()))
                .ReturnsAsync(Token("latest-access", "latest-refresh"));
            ICredentialsManager manager = null;
            using var fixture = new CoreMailboxFixture(
                mailboxFactory: account =>
                {
                    var probe = new OAuthMailbox(manager, account) { AuthenticateReads = false };
                    probes.Enqueue(probe);
                    return probe.Mailbox.Object;
                },
                credentialsFactory: storage => manager = CredentialsManagerCreator.GetCredentialsProvider(storage, refresher.Object));
            await fixture.InitializeAsync().ConfigureAwait(false);
            var account = OAuthAccount("reauthorize");
            await fixture.Native.AddAccountAsync(account).WaitAsync(TestTimeout).ConfigureAwait(false);
            await fixture.Core.GetAccountServiceAsync(account.Email, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(probes.TryPeek(out var original), Is.True);
            Assert.That(await AccessTokenAsync(original.Incoming).ConfigureAwait(false), Is.EqualTo("original-access"));

            var login = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            ((OAuth2Data)login.AuthData).RefreshToken = "new-login";
            var pendingIncoming = manager.CreateIncomingCredentialsProvider(login);
            var pendingOutgoing = manager.CreateOutgoingCredentialsProvider(login);
            Assert.That(await AccessTokenAsync(pendingIncoming).ConfigureAwait(false), Is.EqualTo("validation-access"));
            if (!acceptSameSnapshot)
            {
                Assert.That(await AccessTokenAsync(pendingOutgoing).ConfigureAwait(false), Is.EqualTo("validation-access"));
            }
            Assert.That(((OAuth2Data)login.AuthData).RefreshToken, Is.EqualTo("validated-refresh"));
            Assert.That(((OAuth2Data)(await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false)).AuthData).RefreshToken,
                Is.EqualTo("original-rotated"));
            Assert.That(await AccessTokenAsync(original.Incoming).ConfigureAwait(false), Is.EqualTo("original-access"));

            var acceptedLogin = acceptSameSnapshot ? login : await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            ((OAuth2Data)acceptedLogin.AuthData).RefreshToken = ((OAuth2Data)login.AuthData).RefreshToken;
            await fixture.Core.UpdateAccountAsync(acceptedLogin, OAuthUpdateMode.AcceptNewLogin).WaitAsync(TestTimeout).ConfigureAwait(false);
            await Scheduler(fixture.Core, login).GetActionTask().WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(probes.Count, Is.EqualTo(2));
            var accepted = probes.ToArray()[1];
            Assert.That(await AccessTokenAsync(accepted.Incoming).ConfigureAwait(false), Is.EqualTo("accepted-access"));
            Assert.That(await AccessTokenAsync(accepted.Incoming).ConfigureAwait(false), Is.EqualTo("latest-access"));
            Assert.That(await AccessTokenAsync(accepted.Outgoing).ConfigureAwait(false), Is.EqualTo("latest-access"));
            Assert.That(await AccessTokenAsync(pendingOutgoing).ConfigureAwait(false), Is.EqualTo("latest-access"));
            Assert.That(((OAuth2Data)(await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false)).AuthData).RefreshToken,
                Is.EqualTo("latest-refresh"));
            foreach (string refresh in new[] { "original", "new-login", "validated-refresh", "accepted-refresh" })
            {
                refresher.Verify(x => x.RefreshTokenAsync("test-provider", refresh, It.IsAny<CancellationToken>()), Times.Once);
            }
            refresher.VerifyNoOtherCalls();
        }

        [Test]
        public async Task UnsavedLoginSharesItsLocalRotationBetweenImapAndSmtp()
        {
            var refresher = Refresher("original", "validation-access", "validated-refresh");
            using var fixture = new CoreMailboxFixture(
                credentialsFactory: storage => CredentialsManagerCreator.GetCredentialsProvider(storage, refresher.Object));
            await fixture.InitializeAsync().ConfigureAwait(false);
            var login = OAuthAccount("unsaved-login");
            var incoming = fixture.Core.CredentialsManager.CreateIncomingCredentialsProvider(login);
            var outgoing = fixture.Core.CredentialsManager.CreateOutgoingCredentialsProvider(login);
            var results = await Task.WhenAll(AccessTokenAsync(incoming), AccessTokenAsync(outgoing)).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(results, Is.EqualTo(new[] { "validation-access", "validation-access" }));
            Assert.That(((OAuth2Data)login.AuthData).RefreshToken, Is.EqualTo("validated-refresh"));
            Assert.That(await fixture.Native.ExistsAccountWithEmailAddressAsync(login.Email).WaitAsync(TestTimeout).ConfigureAwait(false), Is.False);
            refresher.Verify(x => x.RefreshTokenAsync("test-provider", "original", It.IsAny<CancellationToken>()), Times.Once);
            refresher.VerifyNoOtherCalls();
        }

        [Test]
        public async Task RefreshPersistenceCanBeRetriedWithoutRefreshingAgain()
        {
            var refresher = Refresher("original", "rotated-access", "rotated-refresh");
            var failure = new IOException("The refreshed token could not be saved.");
            int updates = 0;
            using var fixture = new CoreMailboxFixture(credentialsFactory: storage =>
            {
                var proxy = new Mock<Tuvi.Core.DataStorage.IDataStorage>();
                proxy.Setup(x => x.GetAccountAsync(It.IsAny<EmailAddress>(), It.IsAny<CancellationToken>())).Returns(storage.GetAccountAsync);
                proxy.Setup(x => x.TryUpdateOAuthRefreshTokenAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                    .Returns((int accountId, string assistant, string expected, string refresh, CancellationToken token) =>
                        Interlocked.Increment(ref updates) == 1 ? Task.FromException<bool>(failure) : storage.TryUpdateOAuthRefreshTokenAsync(accountId, assistant, expected, refresh, token));
                return CredentialsManagerCreator.GetCredentialsProvider(proxy.Object, refresher.Object);
            });
            await fixture.InitializeAsync().ConfigureAwait(false);
            var account = OAuthAccount("persistence-retry");
            await fixture.Native.AddAccountAsync(account).WaitAsync(TestTimeout).ConfigureAwait(false);
            var provider = fixture.Core.CredentialsManager.CreateIncomingCredentialsProvider(account);
            Assert.That(await Assert.ThrowsAsync<IOException>(() => AccessTokenAsync(provider)).ConfigureAwait(false), Is.SameAs(failure));
            Assert.That(((OAuth2Data)(await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false)).AuthData).RefreshToken,
                Is.EqualTo("original"));
            Assert.That(await AccessTokenAsync(provider).ConfigureAwait(false), Is.EqualTo("rotated-access"));
            Assert.That(((OAuth2Data)(await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false)).AuthData).RefreshToken,
                Is.EqualTo("rotated-refresh"));
            Assert.That(updates, Is.EqualTo(2));
            refresher.Verify(x => x.RefreshTokenAsync("test-provider", "original", It.IsAny<CancellationToken>()), Times.Once);
            refresher.VerifyNoOtherCalls();
        }

        [Test]
        public async Task SavingAnOldSettingsFormDoesNotRollBackOAuthRotation()
        {
            var refresher = Refresher("original", "access-b", "refresh-b", TimeSpan.Zero);
            refresher.Setup(x => x.RefreshTokenAsync("test-provider", "refresh-b", It.IsAny<CancellationToken>()))
                .ReturnsAsync(Token("access-c", "refresh-c"));
            using var fixture = new CoreMailboxFixture(credentialsFactory: storage => CredentialsManagerCreator.GetCredentialsProvider(storage, refresher.Object));
            var account = OAuthAccount("old-settings");
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var form = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            var provider = fixture.Core.CredentialsManager.CreateIncomingCredentialsProvider(form);
            Assert.That(await AccessTokenAsync(provider).ConfigureAwait(false), Is.EqualTo("access-b"));
            form.MessageFooter = "Saved signature";
            await fixture.Core.UpdateAccountAsync(form, OAuthUpdateMode.PreserveCurrent).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(((OAuth2Data)(await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false)).AuthData).RefreshToken,
                Is.EqualTo("refresh-b"));
            Assert.That(await AccessTokenAsync(provider).ConfigureAwait(false), Is.EqualTo("access-c"));
            fixture.Core.Dispose();
            using var reopened = Tuvi.Core.DataStorage.Impl.DataStorageProvider.GetDataStorage(fixture.FilePath);
            await reopened.OpenAsync("account-removal").WaitAsync(TestTimeout).ConfigureAwait(false);
            var saved = await reopened.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(saved.MessageFooter, Is.EqualTo("Saved signature"));
            Assert.That(((OAuth2Data)saved.AuthData).RefreshToken, Is.EqualTo("refresh-c"));
            var nextRefresher = Refresher("refresh-c", "reopened-access", "refresh-c");
            using var nextManager = CredentialsManagerCreator.GetCredentialsProvider(reopened, nextRefresher.Object);
            Assert.That(await AccessTokenAsync(nextManager.CreateIncomingCredentialsProvider(saved)).ConfigureAwait(false), Is.EqualTo("reopened-access"));
            nextRefresher.Verify(x => x.RefreshTokenAsync("test-provider", "refresh-c", It.IsAny<CancellationToken>()), Times.Once);
        }

        [Test]
        public async Task CompletingRefreshPreservesSettingsSavedDuringItsNetworkRequest()
        {
            var entered = Signal();
            var release = Signal();
            var refresher = new Mock<ITokenRefresher>(MockBehavior.Strict);
            refresher.Setup(x => x.RefreshTokenAsync("test-provider", "original", It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    entered.TrySetResult(true);
                    await release.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                    return Token("rotated-access", "rotated-refresh");
                });
            using var fixture = new CoreMailboxFixture(credentialsFactory: storage => CredentialsManagerCreator.GetCredentialsProvider(storage, refresher.Object));
            var account = OAuthAccount("refresh-settings");
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var form = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            var provider = fixture.Core.CredentialsManager.CreateIncomingCredentialsProvider(form);
            Task<string> refreshing = AccessTokenAsync(provider);
            try
            {
                await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                form.IncomingServerAddress = "new-server.example.test";
                await fixture.Core.UpdateAccountAsync(form, OAuthUpdateMode.PreserveCurrent).WaitAsync(TestTimeout).ConfigureAwait(false);
                release.TrySetResult(true);
                Assert.That(await refreshing.WaitAsync(TestTimeout).ConfigureAwait(false), Is.EqualTo("rotated-access"));
                var saved = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(saved.IncomingServerAddress, Is.EqualTo("new-server.example.test"));
                Assert.That(((OAuth2Data)saved.AuthData).RefreshToken, Is.EqualTo("rotated-refresh"));
            }
            finally
            {
                release.TrySetResult(true);
                await refreshing.WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task AcceptedLoginSupersedesAnOlderRefreshStillWaitingForTheNetwork(bool holdPublication)
        {
            var entered = Signal();
            var release = Signal();
            var savedAuthorization = Signal();
            var releasePublication = Signal();
            var refresher = new Mock<ITokenRefresher>(MockBehavior.Strict);
            refresher.Setup(x => x.RefreshTokenAsync("test-provider", "new-login", It.IsAny<CancellationToken>()))
                .ReturnsAsync(Token("validated-access", "validated-refresh"));
            refresher.Setup(x => x.RefreshTokenAsync("test-provider", "validated-refresh", It.IsAny<CancellationToken>()))
                .ReturnsAsync(Token("accepted-access", "accepted-refresh"));
            refresher.Setup(x => x.RefreshTokenAsync("test-provider", "original", It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    entered.TrySetResult(true);
                    await release.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                    return Token("obsolete-access", "obsolete-refresh");
                });
            using var fixture = new CoreMailboxFixture(credentialsFactory: storage => CredentialsManagerCreator.GetCredentialsProvider(storage, refresher.Object));
            var account = OAuthAccount("refresh-login");
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var login = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            login.Id = 0;
            ((OAuth2Data)login.AuthData).RefreshToken = "new-login";
            var manager = fixture.Core.CredentialsManager;
            Assert.That(await AccessTokenAsync(manager.CreateIncomingCredentialsProvider(login)).ConfigureAwait(false), Is.EqualTo("validated-access"));
            var old = manager.CreateIncomingCredentialsProvider(await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false));
            if (holdPublication)
            {
                int committed = 0;
                int held = 0;
                fixture.Storage.Setup(x => x.UpdateAccountAuthAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()))
                    .Returns(async (Account value, CancellationToken token) =>
                    {
                        await fixture.Native.UpdateAccountAuthAsync(value, token).ConfigureAwait(false);
                        Volatile.Write(ref committed, 1);
                    });
                fixture.Storage.Setup(x => x.GetAccountAsync(account.Email, It.IsAny<CancellationToken>()))
                    .Returns(async (EmailAddress email, CancellationToken token) =>
                    {
                        var saved = await fixture.Native.GetAccountAsync(email, token).ConfigureAwait(false);
                        if (Volatile.Read(ref committed) != 0 && Interlocked.Exchange(ref held, 1) == 0)
                        {
                            savedAuthorization.TrySetResult(true);
                            await releasePublication.Task.WaitAsync(TestTimeout, token).ConfigureAwait(false);
                        }
                        return saved;
                    });
            }
            Task<string> refreshing = AccessTokenAsync(old);
            Task updating = Task.CompletedTask;
            try
            {
                await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                var copy = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
                copy.Id = account.Id;
                copy.AuthData = new OAuth2Data
                {
                    AuthAssistantId = "test-provider",
                    RefreshToken = ((OAuth2Data)login.AuthData).RefreshToken
                };
                updating = fixture.Core.UpdateAccountAsync(copy, OAuthUpdateMode.AcceptNewLogin);
                if (holdPublication)
                {
                    await savedAuthorization.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                }
                else
                {
                    await updating.WaitAsync(TestTimeout).ConfigureAwait(false);
                }
                release.TrySetResult(true);
                Assert.That(await refreshing.WaitAsync(TestTimeout).ConfigureAwait(false), Is.EqualTo("accepted-access"));
                releasePublication.TrySetResult(true);
                await updating.WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(await AccessTokenAsync(old).ConfigureAwait(false), Is.EqualTo("accepted-access"));
                copy.MessageFooter = "Saved after accepting login";
                await fixture.Core.UpdateAccountAsync(copy, OAuthUpdateMode.PreserveCurrent).WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(((OAuth2Data)(await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false)).AuthData).RefreshToken,
                    Is.EqualTo("accepted-refresh"));
                refresher.Verify(x => x.RefreshTokenAsync("test-provider", "original", It.IsAny<CancellationToken>()), Times.Once);
                refresher.Verify(x => x.RefreshTokenAsync("test-provider", "validated-refresh", It.IsAny<CancellationToken>()), Times.Once);
            }
            finally
            {
                release.TrySetResult(true);
                releasePublication.TrySetResult(true);
                try
                {
                    await refreshing.WaitAsync(TestTimeout).ConfigureAwait(false);
                }
                finally
                {
                    await updating.WaitAsync(TestTimeout).ConfigureAwait(false);
                }
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task CommittedLoginRemainsCurrentAfterLateCancellationOrFactoryFailure(bool cancelAfterCommit)
        {
            var refresher = Refresher("original", "old-access", "old-refresh");
            refresher.Setup(x => x.RefreshTokenAsync("test-provider", "new-login", It.IsAny<CancellationToken>()))
                .ReturnsAsync(Token("validated-access", "validated-refresh"));
            refresher.Setup(x => x.RefreshTokenAsync("test-provider", "validated-refresh", It.IsAny<CancellationToken>()))
                .ReturnsAsync(Token("accepted-access", "accepted-refresh"));
            bool failFactory = false;
            var failure = new IOException("Mailbox construction failed after authorization committed.");
            ICredentialsManager manager = null;
            using var fixture = new CoreMailboxFixture(mailboxFactory: account =>
            {
                if (failFactory)
                {
                    throw failure;
                }
                return new OAuthMailbox(manager, account) { AuthenticateReads = false }.Mailbox.Object;
            }, credentialsFactory: storage => manager = CredentialsManagerCreator.GetCredentialsProvider(storage, refresher.Object));
            var account = OAuthAccount("committed-login");
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            int updated = 0;
            fixture.Core.AccountUpdated += (_, _) => ++updated;
            var current = manager.CreateIncomingCredentialsProvider(await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false));
            Assert.That(await AccessTokenAsync(current).ConfigureAwait(false), Is.EqualTo("old-access"));
            var login = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            ((OAuth2Data)login.AuthData).RefreshToken = "new-login";
            Assert.That(await AccessTokenAsync(manager.CreateIncomingCredentialsProvider(login)).ConfigureAwait(false), Is.EqualTo("validated-access"));
            using var cancellation = new CancellationTokenSource();
            fixture.Storage.Setup(x => x.UpdateAccountAuthAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()))
                .Returns(async (Account value, CancellationToken token) =>
                {
                    await fixture.Native.UpdateAccountAuthAsync(value, token).ConfigureAwait(false);
                    if (cancelAfterCommit)
                    {
                        cancellation.Cancel();
                    }
                });
            failFactory = !cancelAfterCommit;
            if (cancelAfterCommit)
            {
                await fixture.Core.UpdateAccountAsync(login, OAuthUpdateMode.AcceptNewLogin, cancellation.Token).WaitAsync(TestTimeout).ConfigureAwait(false);
            }
            else
            {
                Assert.That(await Assert.ThrowsAsync<IOException>(() => fixture.Core.UpdateAccountAsync(login, OAuthUpdateMode.AcceptNewLogin, cancellation.Token).WaitAsync(TestTimeout)).ConfigureAwait(false), Is.SameAs(failure));
            }
            Assert.That(updated, Is.EqualTo(cancelAfterCommit ? 1 : 0));
            Assert.That(((OAuth2Data)(await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false)).AuthData).RefreshToken,
                Is.EqualTo("validated-refresh"));
            Assert.That(await AccessTokenAsync(current).ConfigureAwait(false), Is.EqualTo("accepted-access"));
            Assert.That(((OAuth2Data)(await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false)).AuthData).RefreshToken,
                Is.EqualTo("accepted-refresh"));
            refresher.Verify(x => x.RefreshTokenAsync("test-provider", "validated-refresh", It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task BackupRestoresOAuthIncludingTheInitialTokenAfterRotation(bool restoreInitial)
        {
            string restoredToken = restoreInitial ? "original" : "backup-refresh";
            var refresher = new Mock<ITokenRefresher>(MockBehavior.Strict);
            int initialCalls = 0;
            refresher.Setup(x => x.RefreshTokenAsync("test-provider", "original", It.IsAny<CancellationToken>()))
                .Returns(() => Task.FromResult(Interlocked.Increment(ref initialCalls) == 1
                    ? Token("rotated-access", "rotated-refresh") : Token("restored-access", "after-restore")));
            refresher.Setup(x => x.RefreshTokenAsync("test-provider", "backup-refresh", It.IsAny<CancellationToken>()))
                .ReturnsAsync(Token("restored-access", "after-restore"));
            using var fixture = new CoreMailboxFixture(credentialsFactory: storage => CredentialsManagerCreator.GetCredentialsProvider(storage, refresher.Object));
            var account = OAuthAccount("backup-oauth");
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var manager = fixture.Core.CredentialsManager;
            var provider = manager.CreateIncomingCredentialsProvider(await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false));
            Assert.That(await AccessTokenAsync(provider).ConfigureAwait(false), Is.EqualTo("rotated-access"));
            var backup = OAuthAccount("backup-oauth");
            backup.MessageFooter = "Restored signature";
            ((OAuth2Data)backup.AuthData).RefreshToken = restoredToken;
            await fixture.RestoreAccountFromBackupAsync(backup).WaitAsync(TestTimeout).ConfigureAwait(false);
            var saved = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(saved.Id, Is.EqualTo(account.Id));
            Assert.That(saved.MessageFooter, Is.EqualTo("Restored signature"));
            Assert.That(((OAuth2Data)saved.AuthData).RefreshToken, Is.EqualTo(restoredToken));
            Assert.That(await AccessTokenAsync(provider).ConfigureAwait(false), Is.EqualTo("restored-access"));
            Assert.That(((OAuth2Data)(await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false)).AuthData).RefreshToken,
                Is.EqualTo("after-restore"));
            refresher.Verify(x => x.RefreshTokenAsync("test-provider", restoredToken, It.IsAny<CancellationToken>()), Times.Exactly(restoreInitial ? 2 : 1));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task AnotherAccountsCredentialsDoNotWaitForAnUnrelatedNetworkRefresh(bool cached)
        {
            var entered = Signal();
            var release = Signal();
            var refresher = new Mock<ITokenRefresher>(MockBehavior.Strict);
            int bCalls = 0;
            refresher.Setup(x => x.RefreshTokenAsync("test-provider", "original", It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    entered.TrySetResult(true);
                    await release.Task.ConfigureAwait(false);
                    return Token("a-access", "a-refresh");
                });
            refresher.Setup(x => x.RefreshTokenAsync("test-provider", "b-seed", It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    Interlocked.Increment(ref bCalls);
                    return Task.FromResult(Token("b-access", "b-refresh"));
                });
            using var fixture = new CoreMailboxFixture(credentialsFactory: storage => CredentialsManagerCreator.GetCredentialsProvider(storage, refresher.Object));
            var a = OAuthAccount("independent-a");
            var b = OAuthAccount("independent-b");
            ((OAuth2Data)b.AuthData).RefreshToken = "b-seed";
            await fixture.InitializeAsync(a, b).ConfigureAwait(false);
            await Task.WhenAll(Scheduler(fixture.Core, a).GetActionTask(), Scheduler(fixture.Core, b).GetActionTask()).WaitAsync(TestTimeout).ConfigureAwait(false);
            var manager = fixture.Core.CredentialsManager;
            var bSnapshot = await fixture.Native.GetAccountAsync(b.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            var bProvider = manager.CreateOutgoingCredentialsProvider(bSnapshot);
            if (cached)
            {
                Assert.That(await AccessTokenAsync(manager.CreateIncomingCredentialsProvider(bSnapshot)).ConfigureAwait(false), Is.EqualTo("b-access"));
            }
            int before = bCalls;
            var aProvider = manager.CreateIncomingCredentialsProvider(await fixture.Native.GetAccountAsync(a.Email).WaitAsync(TestTimeout).ConfigureAwait(false));
            Task<AccountCredentials> waiting = aProvider.GetCredentialsAsync(new HashSet<string>(), CancellationToken.None);
            Task<AccountCredentials> other = null;
            try
            {
                await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                other = bProvider.GetCredentialsAsync(new HashSet<string>(), CancellationToken.None);
                Assert.That(((OAuth2Credentials)await other.WaitAsync(TestTimeout).ConfigureAwait(false)).AccessToken, Is.EqualTo("b-access"));
                Assert.That(waiting.IsCompleted, Is.False);
                Assert.That(bCalls - before, Is.EqualTo(cached ? 0 : 1));
            }
            finally
            {
                release.TrySetResult(true);
                await waiting.WaitAsync(TestTimeout).ConfigureAwait(false);
                if (other != null)
                {
                    await other.WaitAsync(TestTimeout).ConfigureAwait(false);
                }
            }
            Assert.That(((OAuth2Data)(await fixture.Native.GetAccountAsync(b.Email).WaitAsync(TestTimeout).ConfigureAwait(false)).AuthData).RefreshToken,
                Is.EqualTo("b-refresh"));
            refresher.Verify(x => x.RefreshTokenAsync("test-provider", "original", It.IsAny<CancellationToken>()), Times.Once);
            Assert.That(bCalls, Is.EqualTo(1));
        }

        [Test]
        public async Task SimultaneousImapAndSmtpShareOneAcceptedAuthorizationsRefresh()
        {
            var entered = Signal();
            var release = Signal();
            var refresher = new Mock<ITokenRefresher>(MockBehavior.Strict);
            refresher.Setup(x => x.RefreshTokenAsync("test-provider", "original", It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    entered.TrySetResult(true);
                    await release.Task.ConfigureAwait(false);
                    return Token("shared-access", "shared-refresh");
                });
            using var fixture = new CoreMailboxFixture(credentialsFactory: storage => CredentialsManagerCreator.GetCredentialsProvider(storage, refresher.Object));
            var account = OAuthAccount("shared-authorization");
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var snapshot = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            var incoming = fixture.Core.CredentialsManager.CreateIncomingCredentialsProvider(snapshot);
            var outgoing = fixture.Core.CredentialsManager.CreateOutgoingCredentialsProvider(snapshot);
            Task<AccountCredentials> first = incoming.GetCredentialsAsync(new HashSet<string>(), CancellationToken.None);
            Task<AccountCredentials> second = null;
            try
            {
                await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                second = outgoing.GetCredentialsAsync(new HashSet<string>(), CancellationToken.None);
                release.TrySetResult(true);
                var results = await Task.WhenAll(first, second).WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(results.Cast<OAuth2Credentials>().Select(credentials => credentials.AccessToken), Is.All.EqualTo("shared-access"));
                Assert.That(((OAuth2Data)(await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false)).AuthData).RefreshToken,
                    Is.EqualTo("shared-refresh"));
                refresher.Verify(x => x.RefreshTokenAsync("test-provider", "original", It.IsAny<CancellationToken>()), Times.Once);
            }
            finally
            {
                release.TrySetResult(true);
                await first.WaitAsync(TestTimeout).ConfigureAwait(false);
                if (second != null)
                {
                    await second.WaitAsync(TestTimeout).ConfigureAwait(false);
                }
            }
        }

        [Test]
        public async Task DisposedManagerCannotCreateANewAuthorizationGate()
        {
            var refresher = Refresher("original", "unused-access", "unused-refresh");
            Mock<Tuvi.Core.DataStorage.IDataStorage> proxy = null;
            using var fixture = new CoreMailboxFixture(credentialsFactory: storage =>
            {
                proxy = new Mock<Tuvi.Core.DataStorage.IDataStorage>();
                proxy.Setup(x => x.GetAccountAsync(It.IsAny<EmailAddress>(), It.IsAny<CancellationToken>())).Returns(storage.GetAccountAsync);
                proxy.Setup(x => x.TryUpdateOAuthRefreshTokenAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                    .Returns(storage.TryUpdateOAuthRefreshTokenAsync);
                return CredentialsManagerCreator.GetCredentialsProvider(proxy.Object, refresher.Object);
            });
            await fixture.InitializeAsync().ConfigureAwait(false);
            var account = OAuthAccount("disposed-manager");
            await fixture.Native.AddAccountAsync(account).WaitAsync(TestTimeout).ConfigureAwait(false);
            var provider = fixture.Core.CredentialsManager.CreateIncomingCredentialsProvider(account);
            fixture.Core.CredentialsManager.Dispose();
            await Assert.ThrowsAsync<ObjectDisposedException>(() => AccessTokenAsync(provider)).ConfigureAwait(false);
            proxy.Verify(x => x.GetAccountAsync(It.IsAny<EmailAddress>(), It.IsAny<CancellationToken>()), Times.Never);
            refresher.VerifyNoOtherCalls();
        }

        private static Mock<ITokenRefresher> Refresher(string refresh, string access, string rotated, TimeSpan? lifetime = null)
        {
            var refresher = new Mock<ITokenRefresher>(MockBehavior.Strict);
            refresher.Setup(x => x.RefreshTokenAsync("test-provider", refresh, It.IsAny<CancellationToken>()))
                .ReturnsAsync(Token(access, rotated, lifetime));
            return refresher;
        }

        private static AuthToken Token(string access, string refresh, TimeSpan? lifetime = null)
        {
            return new AuthToken
            {
                AccessToken = access,
                RefreshToken = refresh,
                ExpiresIn = lifetime ?? TimeSpan.FromHours(1)
            };
        }

        private static async Task RotateAsync(CoreMailboxFixture fixture, ICredentialsManager manager, Account account)
        {
            var snapshot = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            await AccessTokenAsync(manager.CreateIncomingCredentialsProvider(snapshot)).ConfigureAwait(false);
        }

        private static async Task<string> AccessTokenAsync(ICredentialsProvider provider)
        {
            var credentials = (OAuth2Credentials)await provider.GetCredentialsAsync(new HashSet<string>(), CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
            return credentials.AccessToken;
        }

        private sealed class OAuthMailbox
        {
            internal readonly Mock<IMailBox> Mailbox = new Mock<IMailBox>();
            internal readonly ICredentialsProvider Incoming;
            internal readonly ICredentialsProvider Outgoing;
            internal bool AuthenticateReads = true;
            internal string LastAccessToken;
            internal int Disposals;

            internal OAuthMailbox(ICredentialsManager manager, Account account)
            {
                Outgoing = manager.CreateOutgoingCredentialsProvider(account);
                Incoming = manager.CreateIncomingCredentialsProvider(account);
                var inbox = new Folder("Inbox", FolderAttributes.Inbox);
                Mailbox.Setup(x => x.GetFoldersStructureAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new List<Folder> { inbox });
                Mailbox.Setup(x => x.GetDefaultInboxFolderAsync(It.IsAny<CancellationToken>())).ReturnsAsync(inbox);
                Mailbox.Setup(x => x.GetMessagesAsync(It.IsAny<Folder>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).Returns(ReadAsync);
                Mailbox.Setup(x => x.GetLaterMessagesAsync(It.IsAny<Folder>(), It.IsAny<int>(), It.IsAny<Message>(), It.IsAny<CancellationToken>()))
                    .Returns((Folder folder, int count, Message last, CancellationToken token) => ReadAsync(folder, count, token));
                Mailbox.Setup(x => x.Dispose()).Callback(() => Interlocked.Increment(ref Disposals));
            }

            private async Task<IReadOnlyList<Message>> ReadAsync(Folder folder, int count, CancellationToken token)
            {
                if (AuthenticateReads)
                {
                    LastAccessToken = await AccessTokenAsync(Incoming).ConfigureAwait(false);
                }
                return Array.Empty<Message>();
            }
        }
    }
}
