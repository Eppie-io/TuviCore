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
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Tuvi.Core.DataStorage;
using Tuvi.Core.DataStorage.Impl;
using Tuvi.Core.Entities;
using Tuvi.Core.Impl.CredentialsManagement;
using Tuvi.Core.Mail;
using Tuvi.Core.Tests.Infrastructure;
using static Tuvi.Core.Tests.Infrastructure.CoreTestSupport;

namespace Tuvi.Core.Tests
{
    [NonParallelizable]
    public class CoreOAuthAcceptanceTests
    {
        [Test]
        public async Task NewBackupAccountAcceptsOAuthBeforeItsMailboxIsAvailable()
        {
            var failure = new IOException("The restored mailbox is unavailable.");
            var failures = new List<Exception>();
            var refresher = new Mock<ITokenRefresher>(MockBehavior.Strict);
            refresher.Setup(x => x.RefreshTokenAsync("test-provider", "backup-token", It.IsAny<CancellationToken>()))
                .ReturnsAsync(Token("backup-access", "backup-next"));
            using var fixture = new CoreMailboxFixture(mailboxFactory: _ => throw failure,
                credentialsFactory: storage => CredentialsManagerCreator.GetCredentialsProvider(storage, refresher.Object));
            await fixture.InitializeAsync().ConfigureAwait(false);
            var account = OAuthAccount("new-backup-oauth", "backup-token");
            int notifications = 0;
            fixture.Core.ExceptionOccurred += (_, args) => failures.Add(args.Exception);
            fixture.Core.AccountAdded += (_, _) => Interlocked.Increment(ref notifications);

            await fixture.RestoreAccountFromBackupAsync(account).WaitAsync(TestTimeout).ConfigureAwait(false);

            var saved = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(saved.Id, Is.EqualTo(account.Id).And.Positive);
            Assert.That(notifications, Is.EqualTo(1));
            await Scheduler(fixture.Core, account).GetActionTask().WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(failures, Is.EqualTo(new[] { failure }));
            var provider = fixture.Core.CredentialsManager.CreateIncomingCredentialsProvider(saved);
            Assert.That(await AccessTokenAsync(provider).ConfigureAwait(false), Is.EqualTo("backup-access"));
            Assert.That(((OAuth2Data)(await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false)).AuthData).RefreshToken,
                Is.EqualTo("backup-next"));
            refresher.Verify(x => x.RefreshTokenAsync("test-provider", "backup-token", It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task AddingOAuthAccountBindsTheLoginAndPreservesEveryRefresh(bool refreshFirst)
        {
            var refreshingEntered = Signal();
            var releaseRefresh = Signal();
            var foldersRead = Signal();
            var writing = Signal();
            var releaseWrite = Signal();
            var missingAccountRead = Signal();
            var preparing = Signal();
            using var releasePreparation = new ManualResetEventSlim(false);
            int generation = 0;
            int factories = 0;
            int writingStarted = 0;
            var refresher = new Mock<ITokenRefresher>(MockBehavior.Strict);
            refresher.Setup(x => x.RefreshTokenAsync("test-provider", It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(async (string service, string token, CancellationToken cancellationToken) =>
                {
                    int current = Interlocked.Increment(ref generation);
                    if (token != "candidate-c" + current)
                    {
                        throw new InvalidOperationException("Only the latest refresh token can be consumed once.");
                    }
                    if (current == 1)
                    {
                        refreshingEntered.TrySetResult(true);
                        await releaseRefresh.Task.ConfigureAwait(false);
                    }
                    var result = Token("candidate-access-" + current, "candidate-c" + (current + 1));
                    result.ExpiresIn = TimeSpan.Zero;
                    return result;
                });
            var credentialsStorage = new Mock<IDataStorage>();
            using var fixture = new CoreMailboxFixture(mailboxFactory: value =>
            {
                if (Interlocked.Increment(ref factories) == 2)
                {
                    preparing.TrySetResult(true);
                    if (!releasePreparation.Wait(TestTimeout))
                    {
                        throw new TimeoutException("The service preparation was not released.");
                    }
                }
                var inbox = new Folder("Inbox", FolderAttributes.Inbox) { Account = value };
                var mailbox = new Mock<IMailBox>();
                mailbox.Setup(x => x.GetFoldersStructureAsync(It.IsAny<CancellationToken>()))
                    .Callback(() => foldersRead.TrySetResult(true))
                    .ReturnsAsync(new List<Folder> { inbox });
                mailbox.Setup(x => x.GetDefaultInboxFolderAsync(It.IsAny<CancellationToken>())).ReturnsAsync(inbox);
                mailbox.Setup(x => x.GetMessagesAsync(It.IsAny<Folder>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(Array.Empty<Message>());
                mailbox.Setup(x => x.GetLaterMessagesAsync(It.IsAny<Folder>(), It.IsAny<int>(), It.IsAny<Message>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(Array.Empty<Message>());
                return mailbox.Object;
            }, credentialsFactory: storage =>
            {
                credentialsStorage.Setup(x => x.GetAccountAsync(It.IsAny<EmailAddress>(), It.IsAny<CancellationToken>()))
                    .Returns(async (EmailAddress email, CancellationToken token) =>
                    {
                        try
                        {
                            return await storage.GetAccountAsync(email, token).ConfigureAwait(false);
                        }
                        catch (AccountIsNotExistInDatabaseException)
                        {
                            if (Volatile.Read(ref writingStarted) != 0)
                            {
                                missingAccountRead.TrySetResult(true);
                            }
                            throw;
                        }
                    });
                credentialsStorage.Setup(x => x.TryUpdateOAuthRefreshTokenAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                    .Returns(storage.TryUpdateOAuthRefreshTokenAsync);
                return CredentialsManagerCreator.GetCredentialsProvider(credentialsStorage.Object, refresher.Object);
            });
            await fixture.InitializeAsync().ConfigureAwait(false);
            var login = OAuthAccount("adding-oauth", "current-b");
            ((OAuth2Data)login.AuthData).RefreshToken = "candidate-c1";
            var request = OAuthAccount("adding-oauth", "current-b");
            ((OAuth2Data)request.AuthData).RefreshToken = "candidate-c1";
            var incoming = fixture.Core.CredentialsManager.CreateIncomingCredentialsProvider(login);
            var outgoing = fixture.Core.CredentialsManager.CreateOutgoingCredentialsProvider(login);
            Task<string> refreshing = Task.FromResult(string.Empty);
            Task adding = Task.CompletedTask;
            int notifications = 0;
            fixture.Core.AccountAdded += (_, _) => Interlocked.Increment(ref notifications);
            fixture.Storage.Setup(x => x.AddAccountAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()))
                .Returns(async (Account value, CancellationToken token) =>
                {
                    Volatile.Write(ref writingStarted, 1);
                    writing.TrySetResult(true);
                    if (!refreshFirst)
                    {
                        await releaseWrite.Task.ConfigureAwait(false);
                    }
                    await fixture.Native.AddAccountAsync(value, token).ConfigureAwait(false);
                });
            fixture.Security.Setup(x => x.CreateDefaultPgpKeysAsync(It.IsAny<Account>()))
                .Returns(async () =>
                {
                    await refreshing.ConfigureAwait(false);
                });
            try
            {
                if (refreshFirst)
                {
                    refreshing = AccessTokenAsync(incoming);
                    await refreshingEntered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                    adding = fixture.Core.AddAccountAsync(request);
                    await foldersRead.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                }
                else
                {
                    adding = fixture.Core.AddAccountAsync(request);
                    await writing.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                    refreshing = AccessTokenAsync(incoming);
                    await missingAccountRead.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                }
                releaseRefresh.TrySetResult(true);
                releaseWrite.TrySetResult(true);
                Assert.That(await refreshing.WaitAsync(TestTimeout).ConfigureAwait(false), Is.EqualTo("candidate-access-1"));
                await preparing.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                var saved = await fixture.Native.GetAccountAsync(request.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(((OAuth2Data)saved.AuthData).RefreshToken, Is.EqualTo("candidate-c2"));
                Assert.That(await AccessTokenAsync(incoming).ConfigureAwait(false), Is.EqualTo("candidate-access-2"));
                releasePreparation.Set();
                await adding.WaitAsync(TestTimeout).ConfigureAwait(false);
                await Scheduler(fixture.Core, request).GetActionTask().WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(await AccessTokenAsync(outgoing).ConfigureAwait(false), Is.EqualTo("candidate-access-3"));
                Assert.That(login.Id, Is.Zero, "Previously issued providers keep the original unsaved account object.");
                Assert.That(request.Id, Is.Positive);
                Assert.That(notifications, Is.EqualTo(1));
                Assert.That(generation, Is.EqualTo(3));
                await VerifyReopenedAuthorizationAsync(fixture, request, "candidate-c4").ConfigureAwait(false);
            }
            finally
            {
                releaseRefresh.TrySetResult(true);
                releaseWrite.TrySetResult(true);
                releasePreparation.Set();
                await Task.WhenAll(refreshing, adding).WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task AcceptingLoginWaitsForItsInFlightRefresh(bool copiedForm)
        {
            var entered = Signal();
            var release = Signal();
            var refresher = new Mock<ITokenRefresher>(MockBehavior.Strict);
            refresher.Setup(x => x.RefreshTokenAsync("test-provider", "candidate-c1", It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    entered.TrySetResult(true);
                    await release.Task.ConfigureAwait(false);
                    return Token("candidate-access", "candidate-c2");
                });
            using var fixture = new CoreMailboxFixture(credentialsFactory: storage => CredentialsManagerCreator.GetCredentialsProvider(storage, refresher.Object));
            var account = OAuthAccount("refresh-first", "current-b");
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var original = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            var login = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            ((OAuth2Data)login.AuthData).RefreshToken = "candidate-c1";
            var provider = fixture.Core.CredentialsManager.CreateIncomingCredentialsProvider(login);
            Task<string> refreshing = AccessTokenAsync(provider);
            Task accepting = Task.CompletedTask;
            try
            {
                await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                var request = copiedForm
                    ? await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false)
                    : login;
                request.AuthData = new OAuth2Data
                {
                    AuthAssistantId = "test-provider",
                    RefreshToken = "candidate-c1"
                };
                int reads = 0;
                fixture.Storage.Setup(x => x.GetAccountAsync(account.Email, It.IsAny<CancellationToken>()))
                    .Returns((EmailAddress email, CancellationToken token) => Interlocked.Increment(ref reads) == 1
                        ? Task.FromResult(original)
                        : fixture.Native.GetAccountAsync(email, token));
                fixture.Storage.Setup(x => x.UpdateAccountAuthAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()))
                    .Returns(async (Account value, CancellationToken token) =>
                    {
                        await refreshing.ConfigureAwait(false);
                        await fixture.Native.UpdateAccountAuthAsync(value, token).ConfigureAwait(false);
                    });
                accepting = fixture.Core.UpdateAccountAsync(request, OAuthUpdateMode.AcceptNewLogin);
                release.TrySetResult(true);
                Assert.That(await refreshing.WaitAsync(TestTimeout).ConfigureAwait(false), Is.EqualTo("candidate-access"));
                await accepting.WaitAsync(TestTimeout).ConfigureAwait(false);
                refresher.Verify(x => x.RefreshTokenAsync("test-provider", "candidate-c1", It.IsAny<CancellationToken>()), Times.Once);
                await VerifyReopenedAuthorizationAsync(fixture, account).ConfigureAwait(false);
            }
            finally
            {
                release.TrySetResult(true);
                await Task.WhenAll(refreshing, accepting).WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        [Test]
        public async Task RefreshWaitingForAcceptanceContinuesWithTheCommittedLogin()
        {
            var writing = Signal();
            var release = Signal();
            var refresher = new Mock<ITokenRefresher>(MockBehavior.Strict);
            refresher.Setup(x => x.RefreshTokenAsync("test-provider", "candidate-c1", It.IsAny<CancellationToken>()))
                .ReturnsAsync(Token("candidate-access", "candidate-c2"));
            using var fixture = new CoreMailboxFixture(credentialsFactory: storage => CredentialsManagerCreator.GetCredentialsProvider(storage, refresher.Object));
            var account = OAuthAccount("accept-first", "current-b");
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var original = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            var login = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            ((OAuth2Data)login.AuthData).RefreshToken = "candidate-c1";
            var provider = fixture.Core.CredentialsManager.CreateIncomingCredentialsProvider(login);
            var request = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            request.AuthData = new OAuth2Data
            {
                AuthAssistantId = "test-provider",
                RefreshToken = "candidate-c1"
            };
            int committed = 0;
            fixture.Storage.Setup(x => x.GetAccountAsync(account.Email, It.IsAny<CancellationToken>()))
                .Returns((EmailAddress email, CancellationToken token) => Volatile.Read(ref committed) == 0
                    ? Task.FromResult(original)
                    : fixture.Native.GetAccountAsync(email, token));
            fixture.Storage.Setup(x => x.UpdateAccountAuthAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()))
                .Returns(async (Account value, CancellationToken token) =>
                {
                    writing.TrySetResult(true);
                    await release.Task.ConfigureAwait(false);
                    await fixture.Native.UpdateAccountAuthAsync(value, token).ConfigureAwait(false);
                    Volatile.Write(ref committed, 1);
                });
            Task accepting = fixture.Core.UpdateAccountAsync(request, OAuthUpdateMode.AcceptNewLogin);
            Task<string> refreshing = Task.FromResult(string.Empty);
            try
            {
                await writing.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                refreshing = AccessTokenAsync(provider);
                Assert.That(refreshing.IsCompleted, Is.False);
                refresher.Verify(x => x.RefreshTokenAsync("test-provider", "candidate-c1", It.IsAny<CancellationToken>()), Times.Never);
                release.TrySetResult(true);
                await accepting.WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(await refreshing.WaitAsync(TestTimeout).ConfigureAwait(false), Is.EqualTo("candidate-access"));
                refresher.Verify(x => x.RefreshTokenAsync("test-provider", "candidate-c1", It.IsAny<CancellationToken>()), Times.Once);
                await VerifyReopenedAuthorizationAsync(fixture, account).ConfigureAwait(false);
            }
            finally
            {
                release.TrySetResult(true);
                await Task.WhenAll(refreshing, accepting).WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task FailedAcceptancePreservesTheCurrentLoginAndReleasesTheCandidate(bool cancel)
        {
            var refresher = new Mock<ITokenRefresher>(MockBehavior.Strict);
            refresher.Setup(x => x.RefreshTokenAsync("test-provider", "candidate-c1", It.IsAny<CancellationToken>()))
                .ReturnsAsync(Token("candidate-access", "candidate-c2"));
            refresher.Setup(x => x.RefreshTokenAsync("test-provider", "current-b", It.IsAny<CancellationToken>()))
                .ReturnsAsync(Token("current-access", "current-b"));
            using var fixture = new CoreMailboxFixture(credentialsFactory: storage => CredentialsManagerCreator.GetCredentialsProvider(storage, refresher.Object));
            using var cancellation = new CancellationTokenSource();
            var account = OAuthAccount("failed-acceptance", "current-b");
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var login = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            ((OAuth2Data)login.AuthData).RefreshToken = "candidate-c1";
            Assert.That(await AccessTokenAsync(fixture.Core.CredentialsManager.CreateIncomingCredentialsProvider(login)).ConfigureAwait(false), Is.EqualTo("candidate-access"));
            var request = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            request.AuthData = new OAuth2Data
            {
                AuthAssistantId = "test-provider",
                RefreshToken = "candidate-c1"
            };
            var failure = new IOException("The authorization write failed.");
            int writes = 0;
            int notifications = 0;
            fixture.Core.AccountUpdated += (_, _) => ++notifications;
            fixture.Storage.Setup(x => x.UpdateAccountAuthAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()))
                .Returns((Account value, CancellationToken token) =>
                {
                    if (Interlocked.Increment(ref writes) == 1)
                    {
                        if (cancel)
                        {
                            cancellation.Cancel();
                            token.ThrowIfCancellationRequested();
                        }
                        throw failure;
                    }
                    return fixture.Native.UpdateAccountAuthAsync(value, token);
                });
            if (cancel)
            {
                await Assert.CatchAsync<OperationCanceledException>(() => fixture.Core.UpdateAccountAsync(request, OAuthUpdateMode.AcceptNewLogin, cancellation.Token).WaitAsync(TestTimeout)).ConfigureAwait(false);
            }
            else
            {
                Assert.That(await Assert.ThrowsAsync<IOException>(() => fixture.Core.UpdateAccountAsync(request, OAuthUpdateMode.AcceptNewLogin).WaitAsync(TestTimeout)).ConfigureAwait(false), Is.SameAs(failure));
            }
            var saved = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(((OAuth2Data)saved.AuthData).RefreshToken, Is.EqualTo("current-b"));
            Assert.That(await AccessTokenAsync(fixture.Core.CredentialsManager.CreateIncomingCredentialsProvider(saved)).ConfigureAwait(false), Is.EqualTo("current-access"));
            Assert.That(notifications, Is.Zero);
            await fixture.Core.UpdateAccountAsync(request, OAuthUpdateMode.AcceptNewLogin).WaitAsync(TestTimeout).ConfigureAwait(false);
            saved = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(((OAuth2Data)saved.AuthData).RefreshToken, Is.EqualTo("candidate-c2"));
            Assert.That(notifications, Is.EqualTo(1));
            refresher.Verify(x => x.RefreshTokenAsync("test-provider", "candidate-c1", It.IsAny<CancellationToken>()), Times.Once);
        }

        [Test]
        public async Task CancellationWhileWaitingForTheLoginGateAllowsARetry()
        {
            var entered = Signal();
            var release = Signal();
            var refresher = new Mock<ITokenRefresher>(MockBehavior.Strict);
            refresher.Setup(x => x.RefreshTokenAsync("test-provider", "candidate-c1", It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    entered.TrySetResult(true);
                    await release.Task.ConfigureAwait(false);
                    return Token("candidate-access", "candidate-c2");
                });
            using var fixture = new CoreMailboxFixture(credentialsFactory: storage => CredentialsManagerCreator.GetCredentialsProvider(storage, refresher.Object));
            using var cancellation = new CancellationTokenSource();
            var account = OAuthAccount("canceled-gate", "current-b");
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var original = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            var login = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            login.AuthData = new OAuth2Data
            {
                AuthAssistantId = "test-provider",
                RefreshToken = "candidate-c1"
            };
            var request = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            request.AuthData = new OAuth2Data
            {
                AuthAssistantId = "test-provider",
                RefreshToken = "candidate-c1"
            };
            Task<string> refreshing = AccessTokenAsync(fixture.Core.CredentialsManager.CreateIncomingCredentialsProvider(login));
            try
            {
                await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                int reads = 0;
                fixture.Storage.Setup(x => x.GetAccountAsync(account.Email, It.IsAny<CancellationToken>()))
                    .Returns((EmailAddress email, CancellationToken token) => Interlocked.Increment(ref reads) == 1
                        ? Task.FromResult(original)
                        : fixture.Native.GetAccountAsync(email, token));
                Task accepting = fixture.Core.UpdateAccountAsync(request, OAuthUpdateMode.AcceptNewLogin, cancellation.Token);
                Assert.That(accepting.IsCompleted, Is.False);
                cancellation.Cancel();
                await Assert.CatchAsync<OperationCanceledException>(() => accepting.WaitAsync(TestTimeout)).ConfigureAwait(false);
                fixture.Storage.Verify(x => x.UpdateAccountAuthAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()), Times.Never);
                Assert.That(((OAuth2Data)(await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false)).AuthData).RefreshToken, Is.EqualTo("current-b"));
                release.TrySetResult(true);
                await refreshing.WaitAsync(TestTimeout).ConfigureAwait(false);
                await fixture.Core.UpdateAccountAsync(request, OAuthUpdateMode.AcceptNewLogin).WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(((OAuth2Data)(await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false)).AuthData).RefreshToken, Is.EqualTo("candidate-c2"));
            }
            finally
            {
                release.TrySetResult(true);
                await refreshing.WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        private static AuthToken Token(string access, string refresh)
        {
            return new AuthToken
            {
                AccessToken = access,
                RefreshToken = refresh,
                ExpiresIn = TimeSpan.FromHours(1)
            };
        }

        private static async Task<string> AccessTokenAsync(ICredentialsProvider provider)
        {
            var credentials = (OAuth2Credentials)await provider.GetCredentialsAsync(new HashSet<string>()).WaitAsync(TestTimeout).ConfigureAwait(false);
            return credentials.AccessToken;
        }

        private static async Task VerifyReopenedAuthorizationAsync(CoreMailboxFixture fixture, Account account, string refreshToken = "candidate-c2")
        {
            fixture.Core.Dispose();
            using var storage = DataStorageProvider.GetDataStorage(fixture.FilePath);
            await storage.OpenAsync("account-removal").WaitAsync(TestTimeout).ConfigureAwait(false);
            var saved = await storage.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(((OAuth2Data)saved.AuthData).RefreshToken, Is.EqualTo(refreshToken));
            var next = new Mock<ITokenRefresher>(MockBehavior.Strict);
            next.Setup(x => x.RefreshTokenAsync("test-provider", refreshToken, It.IsAny<CancellationToken>()))
                .ReturnsAsync(Token("next-access", "reopened-refresh"));
            using var manager = CredentialsManagerCreator.GetCredentialsProvider(storage, next.Object);
            Assert.That(await AccessTokenAsync(manager.CreateIncomingCredentialsProvider(saved)).ConfigureAwait(false), Is.EqualTo("next-access"));
            next.Verify(x => x.RefreshTokenAsync("test-provider", refreshToken, It.IsAny<CancellationToken>()), Times.Once);
        }
    }
}
