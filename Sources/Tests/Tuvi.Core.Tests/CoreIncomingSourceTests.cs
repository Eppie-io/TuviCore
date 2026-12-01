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
using Tuvi.Core.DataStorage.Impl;
using Tuvi.Core.Entities;
using Tuvi.Core.Impl.CredentialsManagement;
using Tuvi.Core.Mail;
using Tuvi.Core.Tests.Infrastructure;
using static Tuvi.Core.Tests.Infrastructure.CoreTestSupport;

namespace Tuvi.Core.Tests
{
    [NonParallelizable]
    public class CoreIncomingSourceTests
    {
        [TestCase(false)]
        [TestCase(true)]
        public async Task FailedSourceWriteDefersMailboxCreationUntilTheNextCheck(bool cancel)
        {
            var probes = new ConcurrentQueue<SourceMailbox>();
            using var fixture = new CoreMailboxFixture(mailboxFactory: account =>
            {
                var probe = new SourceMailbox(account);
                probes.Enqueue(probe);
                return probe.Mailbox.Object;
            });
            var account = CreateAccount("deferred-source-recovery");
            account.IncomingServerAddress = "a.example.test";
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            int factories = probes.Count;
            int notifications = 0;
            fixture.Core.AccountUpdated += (_, _) => Interlocked.Increment(ref notifications);
            var request = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            request.IncomingServerAddress = "b.example.test";
            var failure = new IOException("The incoming source settings were not written.");
            using var cancellation = new CancellationTokenSource();
            fixture.Storage.Setup(x => x.UpdateAccountAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()))
                .Returns((Account value, CancellationToken token) =>
                {
                    Assert.That(token, Is.EqualTo(cancellation.Token));
                    if (cancel)
                    {
                        cancellation.Cancel();
                        return Task.FromCanceled(token);
                    }
                    return Task.FromException(failure);
                });
            Task changing = fixture.Core.UpdateAccountAsync(request, OAuthUpdateMode.PreserveCurrent, cancellation.Token);
            if (cancel)
            {
                var error = await Assert.CatchAsync<OperationCanceledException>(() => changing.WaitAsync(TestTimeout)).ConfigureAwait(false);
                Assert.That(error.CancellationToken, Is.EqualTo(cancellation.Token));
            }
            else
            {
                Assert.That(await Assert.ThrowsAsync<IOException>(() => changing.WaitAsync(TestTimeout)).ConfigureAwait(false), Is.SameAs(failure));
            }
            Assert.That(probes.Count, Is.EqualTo(factories), "A failed update must leave mailbox creation to the next check.");
            Assert.That(notifications, Is.Zero);
            var saved = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(saved.Id, Is.EqualTo(account.Id));
            Assert.That(saved.IncomingServerAddress, Is.EqualTo("a.example.test"));
            probes.Last().Mailbox.Invocations.Clear();
            await fixture.Core.CheckForNewInboxMessagesAsync().WaitAsync(TestTimeout).ConfigureAwait(false);
            var current = probes.Last();
            Assert.That(current.Server, Is.EqualTo("a.example.test"));
            current.Mailbox.Verify(x => x.GetMessagesAsync(It.Is<Folder>(folder => folder.IsInbox),
                It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [Test]
        public async Task FailedSourceWriteDoesNotStartPollingAnUnregisteredAccount()
        {
            int factories = 0;
            using var fixture = new CoreMailboxFixture(mailboxFactory: account =>
            {
                Interlocked.Increment(ref factories);
                return new SourceMailbox(account).Mailbox.Object;
            });
            var account = CreateAccount("unscheduled-source-failure");
            account.IncomingServerAddress = "a.example.test";
            await fixture.CreateStorageAsync(account).ConfigureAwait(false);
            var request = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            request.IncomingServerAddress = "b.example.test";
            var failure = new IOException("The unscheduled account settings were not written.");
            int notifications = 0;
            fixture.Core.AccountUpdated += (_, _) => Interlocked.Increment(ref notifications);
            fixture.Storage.Setup(x => x.UpdateAccountAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>())).ThrowsAsync(failure);

            var actual = await Assert.ThrowsAsync<IOException>(() =>
                fixture.Core.UpdateAccountAsync(request, OAuthUpdateMode.PreserveCurrent).WaitAsync(TestTimeout)).ConfigureAwait(false);

            Assert.That(actual, Is.SameAs(failure));
            var saved = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(saved.Id, Is.EqualTo(account.Id));
            Assert.That(saved.IncomingServerAddress, Is.EqualTo("a.example.test"));
            Assert.Multiple(() =>
            {
                Assert.That(OwnedCount(fixture.Core), Is.Zero);
                Assert.That(Volatile.Read(ref factories), Is.Zero);
                Assert.That(notifications, Is.Zero);
            });
        }

        [Test]
        public async Task InitializationDoesNotWaitForAnUnavailableMailbox()
        {
            var entered = Signal();
            using var release = new ManualResetEventSlim(false);
            var failures = new ConcurrentQueue<Exception>();
            var probes = new ConcurrentQueue<SourceMailbox>();
            var failure = new IOException("The second mailbox is temporarily unavailable.");
            var a = CreateAccount("independent-a");
            var b = CreateAccount("independent-b");
            int attempts = 0;
            using var fixture = new CoreMailboxFixture(mailboxFactory: account =>
            {
                if (account.Id == b.Id && Interlocked.Increment(ref attempts) == 1)
                {
                    entered.TrySetResult(true);
                    if (!release.Wait(TestTimeout))
                    {
                        throw new TimeoutException("The unavailable mailbox factory was not released.");
                    }
                    throw failure;
                }
                var probe = new SourceMailbox(account);
                probes.Enqueue(probe);
                return probe.Mailbox.Object;
            });
            fixture.Core.ExceptionOccurred += (_, args) => failures.Enqueue(args.Exception);
            await fixture.CreateStorageAsync(a, b).ConfigureAwait(false);
            Task<bool> initialization = fixture.Core.InitializeApplicationAsync("account-removal", CancellationToken.None);
            try
            {
                await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(await initialization.WaitAsync(TestTimeout).ConfigureAwait(false), Is.True);
                await Scheduler(fixture.Core, a).GetActionTask().WaitAsync(TestTimeout).ConfigureAwait(false);
                probes.Single(x => x.Email.Equals(a.Email)).Mailbox.Verify(x => x.GetMessagesAsync(
                    It.Is<Folder>(folder => folder.IsInbox), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
                Assert.That(failures, Is.Empty);
                release.Set();
                await Scheduler(fixture.Core, b).GetActionTask().WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(failures.ToArray(), Is.EqualTo(new[] { failure }));
                await fixture.Core.CheckForNewInboxMessagesAsync().WaitAsync(TestTimeout).ConfigureAwait(false);
                probes.Single(x => x.Email.Equals(b.Email)).Mailbox.Verify(x => x.GetMessagesAsync(
                    It.Is<Folder>(folder => folder.IsInbox), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
                Assert.That(failures.ToArray(), Is.EqualTo(new[] { failure }));
            }
            finally
            {
                release.Set();
                try
                {
                    await initialization.WaitAsync(TestTimeout).ConfigureAwait(false);
                }
                catch (IOException ex) when (ReferenceEquals(ex, failure))
                {
                }
            }
        }

        [Test]
        public async Task ConcurrentStartupChecksEachInboxAndClosesDiscardedMailboxes()
        {
            var aEntered = Signal();
            var bEntered = Signal();
            using var releaseA = new ManualResetEventSlim(false);
            using var releaseB = new ManualResetEventSlim(false);
            var probes = new ConcurrentQueue<SourceMailbox>();
            var failures = new ConcurrentQueue<Exception>();
            var a = CreateAccount("concurrent-start-a");
            var b = CreateAccount("concurrent-start-b");
            int aAttempts = 0;
            int bAttempts = 0;
            using var fixture = new CoreMailboxFixture(mailboxFactory: account =>
            {
                var probe = new SourceMailbox(account);
                probes.Enqueue(probe);
                bool first = account.Id == a.Id
                    ? Interlocked.Increment(ref aAttempts) == 1
                    : Interlocked.Increment(ref bAttempts) == 1;
                if (first)
                {
                    var entered = account.Id == a.Id ? aEntered : bEntered;
                    var release = account.Id == a.Id ? releaseA : releaseB;
                    entered.TrySetResult(true);
                    if (!release.Wait(TestTimeout))
                    {
                        throw new TimeoutException("The concurrent mailbox factory was not released.");
                    }
                }
                return probe.Mailbox.Object;
            });
            fixture.Core.ExceptionOccurred += (_, args) => failures.Enqueue(args.Exception);
            await fixture.CreateStorageAsync(a, b).ConfigureAwait(false);
            Task<bool> initialization = fixture.Core.InitializeApplicationAsync("account-removal", CancellationToken.None);
            try
            {
                await Task.WhenAll(aEntered.Task, bEntered.Task).WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(await initialization.WaitAsync(TestTimeout).ConfigureAwait(false), Is.True);
                releaseA.Set();
                await Scheduler(fixture.Core, a).GetActionTask().WaitAsync(TestTimeout).ConfigureAwait(false);
                releaseB.Set();
                await Scheduler(fixture.Core, b).GetActionTask().WaitAsync(TestTimeout).ConfigureAwait(false);
                foreach (var account in new[] { a, b })
                {
                    var used = probes.Where(x => x.Email.Equals(account.Email) && x.FolderReads != 0).ToArray();
                    Assert.That(used, Has.Length.EqualTo(1));
                    used[0].Mailbox.Verify(x => x.GetMessagesAsync(
                        It.Is<Folder>(folder => folder.IsInbox), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
                }
                foreach (var discarded in probes.Where(x => x.FolderReads == 0))
                {
                    Assert.That(discarded.Disposals, Is.EqualTo(1));
                    discarded.Mailbox.Verify(x => x.GetMessagesAsync(It.IsAny<Folder>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
                }
                Assert.That(failures, Is.Empty);
                Assert.That(OwnedCount(fixture.Core), Is.EqualTo(2));
            }
            finally
            {
                releaseA.Set();
                releaseB.Set();
                await initialization.WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        [Test]
        public async Task FailedDeletionRestoresPollingBeforeItsMailboxCanBeCreated()
        {
            var probes = new ConcurrentQueue<SourceMailbox>();
            var failures = new ConcurrentQueue<Exception>();
            var factoryFailure = new IOException("The recovered mailbox is temporarily unavailable.");
            var deletionFailure = new IOException("The account transaction failed before commit.");
            int failNextFactory = 0;
            using var fixture = new CoreMailboxFixture(mailboxFactory: account =>
            {
                if (Interlocked.Exchange(ref failNextFactory, 0) != 0)
                {
                    throw factoryFailure;
                }
                var probe = new SourceMailbox(account);
                probes.Enqueue(probe);
                return probe.Mailbox.Object;
            });
            var account = CreateAccount("recovered-startup");
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            fixture.Storage.Setup(x => x.GetMessageListAsync(account.Email, It.IsAny<string>(), It.IsAny<(uint, uint)>(), true, It.IsAny<CancellationToken>()))
                .Returns((EmailAddress email, string folder, (uint, uint) range, bool fast, CancellationToken token) =>
                    fixture.Native.GetMessageListAsync(email, folder, range, fast, token));
            var saved = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            var message = new Message
            {
                Id = 73,
                Folder = saved.DefaultInboxFolder,
                Subject = "Preserved after failed deletion",
                TextBody = "The mailbox factory must not prevent the next poll."
            };
            await fixture.Native.AddMessageAsync(account.Email, message).WaitAsync(TestTimeout).ConfigureAwait(false);
            fixture.Core.ExceptionOccurred += (_, args) => failures.Enqueue(args.Exception);
            fixture.Storage.Setup(x => x.DeleteAccountAsync(It.IsAny<Account>(), CancellationToken.None)).ThrowsAsync(deletionFailure);
            Volatile.Write(ref failNextFactory, 1);

            var actual = await Assert.ThrowsAsync<IOException>(() =>
                fixture.Core.DeleteAccountAsync(account, CancellationToken.None).WaitAsync(TestTimeout)).ConfigureAwait(false);

            Assert.That(actual, Is.SameAs(deletionFailure));
            await Scheduler(fixture.Core, account).GetActionTask().WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(failures.ToArray(), Is.EqualTo(new[] { factoryFailure }));
            var stored = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(stored.Id, Is.EqualTo(account.Id));
            var preserved = await fixture.Native.GetMessageAsync(account.Email, saved.DefaultInboxFolder.FullName, message.Id).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(preserved.Subject, Is.EqualTo(message.Subject));
            Assert.That(preserved.TextBody, Is.EqualTo(message.TextBody));
            await fixture.Core.CheckForNewInboxMessagesAsync().WaitAsync(TestTimeout).ConfigureAwait(false);
            probes.Last().Mailbox.Verify(x => x.GetLaterMessagesAsync(It.Is<Folder>(folder => folder.IsInbox),
                It.IsAny<int>(), It.IsAny<Message>(), It.IsAny<CancellationToken>()), Times.Once);
            Assert.That(failures.ToArray(), Is.EqualTo(new[] { factoryFailure }));
            Assert.That(OwnedCount(fixture.Core), Is.EqualTo(1));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task MailCheckRecoversTheCommittedSourceAfterMailboxFactoryFailures(bool tick)
        {
            var probes = new ConcurrentQueue<SourceMailbox>();
            var failures = new ConcurrentQueue<Exception>();
            var failure = new IOException("The new server mailbox is temporarily unavailable.");
            int unavailable = 1;
            int attempts = 0;
            using var fixture = new CoreMailboxFixture(mailboxFactory: account =>
            {
                if (account.IncomingServerAddress == "b.example.test")
                {
                    Interlocked.Increment(ref attempts);
                    if (Volatile.Read(ref unavailable) != 0)
                    {
                        throw failure;
                    }
                }
                var probe = new SourceMailbox(account);
                if (probe.Server == "b.example.test")
                {
                    static IReadOnlyList<Message> ReceivedMessages(Folder folder)
                    {
                        return folder.IsInbox
                            ? new[]
                            {
                                new Message
                                {
                                    Id = 73,
                                    Folder = folder,
                                    Subject = "Recovered new server message",
                                    TextBody = "The recovered mailbox received this message."
                                }
                            }
                            : Array.Empty<Message>();
                    }
                    probe.Mailbox.Setup(x => x.GetMessagesAsync(It.IsAny<Folder>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                        .Returns((Folder folder, int count, CancellationToken token) => Task.FromResult(ReceivedMessages(folder)));
                    probe.Mailbox.Setup(x => x.GetEarlierMessagesForSynchronizationAsync(It.IsAny<Folder>(), It.IsAny<int>(), It.IsAny<Message>(), It.IsAny<CancellationToken>()))
                        .Returns((Folder folder, int count, Message from, CancellationToken token) => Task.FromResult(
                            from.Id > 73 ? ReceivedMessages(folder) : Array.Empty<Message>()));
                }
                probes.Enqueue(probe);
                return probe.Mailbox.Object;
            });
            var account = CreateAccount("factory-recovery");
            account.IncomingServerAddress = "a.example.test";
            await fixture.InitializeAsync(account).ConfigureAwait(false);
            var scheduler = Scheduler(fixture.Core, account);
            await scheduler.GetActionTask().WaitAsync(TestTimeout).ConfigureAwait(false);
            fixture.Core.ExceptionOccurred += (_, args) => failures.Enqueue(args.Exception);
            fixture.Storage.Setup(x => x.GetMessageListAsync(account.Email, It.IsAny<string>(), It.IsAny<(uint, uint)>(), true, It.IsAny<CancellationToken>()))
                .Returns((EmailAddress email, string folder, (uint, uint) range, bool fast, CancellationToken token) =>
                    fixture.Native.GetMessageListAsync(email, folder, range, fast, token));
            fixture.Storage.Setup(x => x.UpdateMessagesFlagsAsync(account.Email, It.IsAny<IEnumerable<Message>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .Returns(fixture.Native.UpdateMessagesFlagsAsync);
            var request = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            request.IncomingServerAddress = "b.example.test";
            request.SynchronizationInterval = 60;
            Assert.That(await Assert.ThrowsAsync<IOException>(() => fixture.Core.UpdateAccountAsync(request, OAuthUpdateMode.PreserveCurrent).WaitAsync(TestTimeout)).ConfigureAwait(false), Is.SameAs(failure));
            Assert.That((await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false)).IncomingServerAddress, Is.EqualTo("b.example.test"));
            Assert.That(attempts, Is.EqualTo(1));
            Assert.That(probes.Single().Disposals, Is.EqualTo(1));
            Assert.That(Scheduler(fixture.Core, account), Is.SameAs(scheduler));
            Assert.That(failures, Is.Empty);

            await (tick ? Tick(scheduler) : fixture.Core.CheckForNewInboxMessagesAsync()).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.Multiple(() =>
            {
                Assert.That(attempts, Is.EqualTo(2), "One check must make one recovery attempt without a service lookup.");
                Assert.That(failures.ToArray(), Is.EqualTo(new[] { failure }));
                if (tick)
                {
                    Assert.That(scheduler.Interval, Is.EqualTo(TimeSpan.FromMinutes(60).TotalMilliseconds));
                }
            });
            Volatile.Write(ref unavailable, 0);
            await (tick ? Tick(scheduler) : fixture.Core.CheckForNewInboxMessagesAsync()).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(attempts, Is.EqualTo(3));
            Assert.That(failures.ToArray(), Is.EqualTo(new[] { failure }));
            var recovered = probes.Last();
            Assert.That(recovered.Server, Is.EqualTo("b.example.test"));
            Assert.That(recovered.FolderReads, Is.EqualTo(1));
            var message = await fixture.Native.GetMessageAsync(account.Email, "INBOX", 73).WaitAsync(TestTimeout).ConfigureAwait(false);
            Assert.That(message.Subject, Is.EqualTo("Recovered new server message"));
            Assert.That(message.TextBody, Is.EqualTo("The recovered mailbox received this message."));
            Assert.That(OwnedCount(fixture.Core), Is.EqualTo(1));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task SourceChangeWaitsForChecksInEveryPreviousService(bool alreadyRetired)
        {
            var probes = new ConcurrentQueue<SourceMailbox>();
            using var fixture = new CoreMailboxFixture(mailboxFactory: account =>
            {
                var probe = new SourceMailbox(account);
                probes.Enqueue(probe);
                return probe.Mailbox.Object;
            });
            var account = CreateAccount("source-switch");
            account.IncomingServerAddress = "a.example.test";
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var first = probes.Single();
            Volatile.Write(ref first.HoldNextFolderRead, 1);
            Task checking = fixture.Core.CheckForNewInboxMessagesAsync();
            Task changing = Task.CompletedTask;
            Task<IAccountService> lookup = Task.FromResult<IAccountService>(null);
            Task<IAccountService> notificationLookup = Task.FromResult<IAccountService>(null);
            try
            {
                await first.Entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                if (alreadyRetired)
                {
                    var replacement = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
                    replacement.OutgoingServerAddress = "replacement-smtp.example.test";
                    await fixture.Core.UpdateAccountAsync(replacement, OAuthUpdateMode.PreserveCurrent).WaitAsync(TestTimeout).ConfigureAwait(false);
                    Assert.That(probes.Count, Is.EqualTo(2));
                }
                var original = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
                var request = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
                request.IncomingServerAddress = "b.example.test";
                int reads = 0;
                int writes = 0;
                fixture.Storage.Setup(x => x.GetAccountAsync(account.Email, It.IsAny<CancellationToken>()))
                    .Returns((EmailAddress email, CancellationToken token) => Interlocked.Increment(ref reads) == 1
                        ? Task.FromResult(original)
                        : fixture.Native.GetAccountAsync(email, token));
                fixture.Storage.Setup(x => x.UpdateAccountAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()))
                    .Returns((Account value, CancellationToken token) =>
                    {
                        Interlocked.Increment(ref writes);
                        return fixture.Native.UpdateAccountAsync(value, token);
                    });
                fixture.Core.AccountUpdated += (_, _) => notificationLookup = fixture.Core.GetAccountServiceAsync(account.Email, CancellationToken.None);
                changing = fixture.Core.UpdateAccountAsync(request, OAuthUpdateMode.PreserveCurrent);
                lookup = fixture.Core.GetAccountServiceAsync(account.Email, CancellationToken.None);
                Assert.That(Volatile.Read(ref writes), Is.Zero, "The previous source must finish before settings are written.");
                Assert.That(changing.IsCompleted, Is.False);
                Assert.That(lookup.IsCompleted, Is.False);
                Assert.That(probes.Any(x => x.Server == "b.example.test"), Is.False);
                first.Release.TrySetResult(true);
                await Task.WhenAll(checking, changing).WaitAsync(TestTimeout).ConfigureAwait(false);
                var current = await lookup.WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(await notificationLookup.WaitAsync(TestTimeout).ConfigureAwait(false), Is.SameAs(current));
                Assert.That(first.HeldCompletions, Is.EqualTo(1));
                Assert.That(first.Disposals, Is.EqualTo(1));
                Assert.That(writes, Is.EqualTo(1));
                await current.UpdateFolderStructureAsync(CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
                var saved = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
                var folder = saved.FoldersStructure.Single(x => x.FullName == "NewServerFolder");
                await current.ReceiveNewMessagesInFolderAsync(folder).WaitAsync(TestTimeout).ConfigureAwait(false);
                fixture.Core.Dispose();
                using var reopened = DataStorageProvider.GetDataStorage(fixture.FilePath);
                await reopened.OpenAsync("account-removal").WaitAsync(TestTimeout).ConfigureAwait(false);
                saved = await reopened.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(saved.IncomingServerAddress, Is.EqualTo("b.example.test"));
                Assert.That(saved.FoldersStructure.Any(x => x.FullName == "NewServerFolder"), Is.True);
                var message = await reopened.GetMessageAsync(account.Email, "NewServerFolder", 42).WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(message.Subject, Is.EqualTo("New server subject"));
                Assert.That(message.TextBody, Is.EqualTo("New server body"));
            }
            finally
            {
                first.Release.TrySetResult(true);
                await Task.WhenAll(checking, changing, lookup, notificationLookup).WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task FailedSourceChangeRestoresManualPollingAndReleasesWaiters(bool cancel)
        {
            var probes = new ConcurrentQueue<SourceMailbox>();
            using var fixture = new CoreMailboxFixture(mailboxFactory: account =>
            {
                var probe = new SourceMailbox(account);
                probes.Enqueue(probe);
                return probe.Mailbox.Object;
            });
            using var cancellation = new CancellationTokenSource();
            var account = CreateAccount("failed-source-switch");
            account.IncomingServerAddress = "a.example.test";
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var first = probes.Single();
            var original = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            var request = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            request.IncomingServerAddress = "b.example.test";
            int notifications = 0;
            fixture.Core.AccountUpdated += (_, _) => ++notifications;
            var failure = new IOException("The source settings write failed.");
            fixture.Storage.Setup(x => x.UpdateAccountAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>())).ThrowsAsync(failure);
            Volatile.Write(ref first.HoldNextFolderRead, 1);
            Task checking = fixture.Core.CheckForNewInboxMessagesAsync();
            Task changing = Task.CompletedTask;
            Task<IAccountService> lookup = Task.FromResult<IAccountService>(null);
            try
            {
                await first.Entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                int reads = 0;
                fixture.Storage.Setup(x => x.GetAccountAsync(account.Email, It.IsAny<CancellationToken>()))
                    .Returns((EmailAddress email, CancellationToken token) => Interlocked.Increment(ref reads) == 1
                        ? Task.FromResult(original)
                        : fixture.Native.GetAccountAsync(email, token));
                changing = fixture.Core.UpdateAccountAsync(request, OAuthUpdateMode.PreserveCurrent, cancellation.Token);
                lookup = fixture.Core.GetAccountServiceAsync(account.Email, CancellationToken.None);
                Assert.That(lookup.IsCompleted, Is.False);
                if (cancel)
                {
                    cancellation.Cancel();
                    await Assert.CatchAsync<OperationCanceledException>(() => changing.WaitAsync(TestTimeout)).ConfigureAwait(false);
                }
                else
                {
                    first.Release.TrySetResult(true);
                    Assert.That(await Assert.ThrowsAsync<IOException>(() => changing.WaitAsync(TestTimeout)).ConfigureAwait(false), Is.SameAs(failure));
                }
                await lookup.WaitAsync(TestTimeout).ConfigureAwait(false);
                first.Release.TrySetResult(true);
                await checking.WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(probes.Count, Is.EqualTo(2));
                var restored = probes.Last();
                int before = Volatile.Read(ref restored.FolderReads);
                await fixture.Core.CheckForNewInboxMessagesAsync().WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(restored.FolderReads, Is.EqualTo(before + 1));
                Assert.That(restored.Server, Is.EqualTo("a.example.test"));
                Assert.That((await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false)).IncomingServerAddress, Is.EqualTo("a.example.test"));
                Assert.That(notifications, Is.Zero);
                Assert.That(OwnedCount(fixture.Core), Is.EqualTo(1));
            }
            finally
            {
                first.Release.TrySetResult(true);
                await Task.WhenAll(checking, lookup).WaitAsync(TestTimeout).ConfigureAwait(false);
                try
                {
                    await changing.WaitAsync(TestTimeout).ConfigureAwait(false);
                }
                catch (IOException ex) when (ReferenceEquals(ex, failure))
                {
                }
                catch (OperationCanceledException) when (cancel)
                {
                }
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ActiveCheckAndCancellationCallbackCannotChangeTheirIncomingSource(bool cancellationCallback)
        {
            using var fixture = new CoreMailboxFixture();
            var account = CreateAccount("source-reentry");
            account.IncomingServerAddress = "a.example.test";
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var request = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            request.IncomingServerAddress = "b.example.test";
            var entered = Signal();
            var releaseAction = Signal();
            var enteredCallback = Signal();
            var attempted = Signal();
            using var invoke = new ManualResetEventSlim(false);
            Task reentry = null;
            int immediate = 0;
            Action reenter = () =>
            {
                reentry = fixture.Core.UpdateAccountAsync(request, OAuthUpdateMode.PreserveCurrent);
                Volatile.Write(ref immediate, reentry.IsCompleted ? 1 : 0);
                attempted.TrySetResult(true);
            };
            CancellationTokenRegistration registration = default;
            fixture.Receive = async (folder, token) =>
            {
                if (cancellationCallback)
                {
                    registration = token.Register(() =>
                    {
                        enteredCallback.TrySetResult(true);
                        if (!invoke.Wait(TestTimeout))
                        {
                            throw new TimeoutException("The cancellation callback was not released.");
                        }
                        reenter();
                    });
                    entered.TrySetResult(true);
                    await releaseAction.Task.ConfigureAwait(false);
                    return Array.Empty<Message>();
                }
                return new[] { new Message {
Id = 9,
Folder = folder,
Subject = "Source reentry"
} };
            };
            fixture.Mailbox.Setup(x => x.GetEarlierMessagesForSynchronizationAsync(It.IsAny<Folder>(), It.IsAny<int>(), It.IsAny<Message>(), It.IsAny<CancellationToken>()))
                .Returns((Folder folder, int count, Message from, CancellationToken token) => Task.FromResult<IReadOnlyList<Message>>(
                    from.Id > 9 ? new[] { new Message {
Id = 9,
Folder = folder,
Subject = "Source reentry"
} } : Array.Empty<Message>()));
            fixture.Core.MessagesReceived += (_, _) => reenter();
            Task checking = fixture.Core.CheckForNewInboxMessagesAsync();
            Task canceling = Task.CompletedTask;
            try
            {
                if (cancellationCallback)
                {
                    await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                    canceling = Task.Run(Scheduler(fixture.Core, account).Cancel);
                    await enteredCallback.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                    releaseAction.TrySetResult(true);
                    await checking.WaitAsync(TestTimeout).ConfigureAwait(false);
                    Assert.That(Scheduler(fixture.Core, account).GetActionTask().IsCompleted, Is.True);
                    invoke.Set();
                }
                await attempted.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                await Task.WhenAll(checking, canceling).WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(immediate, Is.EqualTo(1));
                await Assert.ThrowsAsync<InvalidOperationException>(() => reentry.WaitAsync(TestTimeout)).ConfigureAwait(false);
                fixture.Storage.Verify(x => x.UpdateAccountAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()), Times.Never);
                fixture.Storage.Verify(x => x.UpdateAccountAuthAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()), Times.Never);
                Assert.That((await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false)).IncomingServerAddress, Is.EqualTo("a.example.test"));
            }
            finally
            {
                releaseAction.TrySetResult(true);
                invoke.Set();
                await Task.WhenAll(checking, canceling).WaitAsync(TestTimeout).ConfigureAwait(false);
                if (reentry != null)
                {
                    try
                    {
                        await reentry.WaitAsync(TestTimeout).ConfigureAwait(false);
                    }
                    catch (InvalidOperationException)
                    {
                    }
                }
                registration.Dispose();
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task CombinedSourceChangeLeavesTheLoginGateFreeUntilOldMailOperationsFinish(bool currentLogin)
        {
            var enteredRefresh = Signal();
            var releaseRefresh = Signal();
            var probes = new ConcurrentQueue<SourceMailbox>();
            var refresher = new Mock<ITokenRefresher>(MockBehavior.Strict);
            refresher.Setup(x => x.RefreshTokenAsync("test-provider", "candidate-c1", It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    enteredRefresh.TrySetResult(true);
                    await releaseRefresh.Task.ConfigureAwait(false);
                    return new AuthToken
                    {
                        AccessToken = "first-access",
                        RefreshToken = "candidate-c2",
                        ExpiresIn = TimeSpan.Zero
                    };
                });
            refresher.Setup(x => x.RefreshTokenAsync("test-provider", "candidate-c2", It.IsAny<CancellationToken>()))
                .ReturnsAsync(new AuthToken
                {
                    AccessToken = "second-access",
                    RefreshToken = "candidate-c3",
                    ExpiresIn = TimeSpan.FromHours(1)
                });
            using var fixture = new CoreMailboxFixture(
                mailboxFactory: account =>
                {
                    var probe = new SourceMailbox(account);
                    probes.Enqueue(probe);
                    return probe.Mailbox.Object;
                },
                credentialsFactory: storage => CredentialsManagerCreator.GetCredentialsProvider(storage, refresher.Object));
            var account = CreateAccount("combined-source-login");
            account.IncomingServerAddress = "a.example.test";
            account.AuthData = new OAuth2Data
            {
                AuthAssistantId = "test-provider",
                RefreshToken = currentLogin ? "candidate-c1" : "current-b"
            };
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var original = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            var request = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            request.IncomingServerAddress = "b.example.test";
            request.AuthData = new OAuth2Data
            {
                AuthAssistantId = "test-provider",
                RefreshToken = "candidate-c1"
            };
            var login = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            login.AuthData = new OAuth2Data
            {
                AuthAssistantId = "test-provider",
                RefreshToken = "candidate-c1"
            };
            var provider = fixture.Core.CredentialsManager.CreateIncomingCredentialsProvider(login);
            var first = probes.Single();
            first.AfterHeldRead = async () => Assert.That(await AccessTokenAsync(provider).ConfigureAwait(false), Is.EqualTo("second-access"));
            Volatile.Write(ref first.HoldNextFolderRead, 1);
            Task checking = fixture.Core.CheckForNewInboxMessagesAsync();
            Task<string> refreshing = Task.FromResult(string.Empty);
            Task changing = Task.CompletedTask;
            try
            {
                await first.Entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                refreshing = AccessTokenAsync(provider);
                await enteredRefresh.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                int reads = 0;
                fixture.Storage.Setup(x => x.GetAccountAsync(account.Email, It.IsAny<CancellationToken>()))
                    .Returns((EmailAddress email, CancellationToken token) => Interlocked.Increment(ref reads) == 1
                        ? Task.FromResult(original)
                        : fixture.Native.GetAccountAsync(email, token));
                changing = fixture.Core.UpdateAccountAsync(request, OAuthUpdateMode.AcceptNewLogin);
                releaseRefresh.TrySetResult(true);
                Assert.That(await refreshing.WaitAsync(TestTimeout).ConfigureAwait(false), Is.EqualTo("first-access"));
                Assert.That(changing.IsCompleted, Is.False);
                first.Release.TrySetResult(true);
                await Task.WhenAll(checking, changing).WaitAsync(TestTimeout).ConfigureAwait(false);
                var stored = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(stored.IncomingServerAddress, Is.EqualTo("b.example.test"));
                Assert.That(((OAuth2Data)stored.AuthData).RefreshToken, Is.EqualTo("candidate-c3"));
                refresher.Verify(x => x.RefreshTokenAsync("test-provider", "candidate-c1", It.IsAny<CancellationToken>()), Times.Once);
                refresher.Verify(x => x.RefreshTokenAsync("test-provider", "candidate-c2", It.IsAny<CancellationToken>()), Times.Once);
            }
            finally
            {
                releaseRefresh.TrySetResult(true);
                first.Release.TrySetResult(true);
                await Task.WhenAll(checking, changing, refreshing).WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ShutdownWaitsForFailedSourceWriteWithoutCreatingAnotherMailbox(bool reset)
        {
            var probes = new ConcurrentQueue<SourceMailbox>();
            using var fixture = new CoreMailboxFixture(mailboxFactory: account =>
            {
                var probe = new SourceMailbox(account);
                probes.Enqueue(probe);
                return probe.Mailbox.Object;
            });
            var account = CreateAccount("shutdown-source-recovery");
            account.IncomingServerAddress = "a.example.test";
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var request = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            request.IncomingServerAddress = "b.example.test";
            var writing = Signal();
            var release = Signal();
            var failure = new IOException("The source write failed before commit.");
            fixture.Storage.Setup(x => x.UpdateAccountAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()))
                .Returns(async (Account value, CancellationToken token) =>
                {
                    writing.TrySetResult(true);
                    await release.Task.ConfigureAwait(false);
                    throw failure;
                });
            Task changing = fixture.Core.UpdateAccountAsync(request, OAuthUpdateMode.PreserveCurrent);
            Task shutdown = Task.CompletedTask;
            try
            {
                await writing.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                shutdown = reset ? fixture.Core.ResetApplicationAsync() : fixture.Core.BeginDispose();
                Assert.That(shutdown.IsCompleted, Is.False);
                fixture.Storage.Verify(x => x.Dispose(), Times.Never);
                fixture.Security.Verify(x => x.ResetAsync(), Times.Never);
                var saved = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(saved.Id, Is.EqualTo(account.Id));
                Assert.That(saved.IncomingServerAddress, Is.EqualTo("a.example.test"));
                release.TrySetResult(true);
                Assert.That(await Assert.ThrowsAsync<IOException>(() => changing.WaitAsync(TestTimeout)).ConfigureAwait(false), Is.SameAs(failure));
                await shutdown.WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(probes.Count, Is.EqualTo(1));
                fixture.Core.Dispose();
                fixture.Storage.Verify(x => x.Dispose(), Times.Once);
            }
            finally
            {
                release.TrySetResult(true);
                try
                {
                    await changing.WaitAsync(TestTimeout).ConfigureAwait(false);
                }
                catch (IOException ex) when (ReferenceEquals(ex, failure))
                {
                }
                await shutdown.WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        [Test]
        public async Task DeletionDuringFailedSourceWriteDoesNotResurrectTheRemovedAccount()
        {
            int created = 0;
            using var fixture = new CoreMailboxFixture(mailboxFactory: account =>
            {
                Interlocked.Increment(ref created);
                return new SourceMailbox(account).Mailbox.Object;
            });
            var account = CreateAccount("deleted-source-recovery");
            account.IncomingServerAddress = "a.example.test";
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var request = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            request.IncomingServerAddress = "b.example.test";
            var writing = Signal();
            var release = Signal();
            var failure = new IOException("The source write failed before deletion.");
            fixture.Storage.Setup(x => x.UpdateAccountAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()))
                .Returns(async (Account value, CancellationToken token) =>
                {
                    writing.TrySetResult(true);
                    await release.Task.ConfigureAwait(false);
                    throw failure;
                });
            Task changing = fixture.Core.UpdateAccountAsync(request, OAuthUpdateMode.PreserveCurrent);
            try
            {
                await writing.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                await fixture.Core.DeleteAccountAsync(account, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
                release.TrySetResult(true);
                Assert.That(await Assert.ThrowsAsync<IOException>(() => changing.WaitAsync(TestTimeout)).ConfigureAwait(false), Is.SameAs(failure));
                Assert.That(await fixture.Native.ExistsAccountWithEmailAddressAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false), Is.False);
                Assert.That(created, Is.EqualTo(1));
                Assert.That(OwnedCount(fixture.Core), Is.Zero);
            }
            finally
            {
                release.TrySetResult(true);
                try
                {
                    await changing.WaitAsync(TestTimeout).ConfigureAwait(false);
                }
                catch (IOException ex) when (ReferenceEquals(ex, failure))
                {
                }
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task InitializationAndBackupJoinTheSourceTransition(bool restoreBackup)
        {
            var probes = new ConcurrentQueue<SourceMailbox>();
            using var fixture = new CoreMailboxFixture(mailboxFactory: account =>
            {
                var probe = new SourceMailbox(account);
                probes.Enqueue(probe);
                return probe.Mailbox.Object;
            });
            var account = CreateAccount("source-transition-entry");
            account.IncomingServerAddress = "a.example.test";
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var original = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            var request = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            request.IncomingServerAddress = "b.example.test";
            var first = probes.Single();
            Volatile.Write(ref first.HoldNextFolderRead, 1);
            Task checking = fixture.Core.CheckForNewInboxMessagesAsync();
            Task changing = Task.CompletedTask;
            Task entering = Task.CompletedTask;
            try
            {
                await first.Entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                int reads = 0;
                fixture.Storage.Setup(x => x.GetAccountAsync(account.Email, It.IsAny<CancellationToken>()))
                    .Returns((EmailAddress email, CancellationToken token) => Interlocked.Increment(ref reads) == 1
                        ? Task.FromResult(original)
                        : fixture.Native.GetAccountAsync(email, token));
                changing = fixture.Core.UpdateAccountAsync(request, OAuthUpdateMode.PreserveCurrent);
                entering = restoreBackup
                    ? fixture.RestoreAccountFromBackupAsync(original)
                    : fixture.Core.InitializeApplicationAsync("account-removal", CancellationToken.None);
                Assert.That(entering.IsCompleted, Is.False);
                Assert.That(changing.IsCompleted, Is.False);
                fixture.Security.Verify(x => x.StartAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
                first.Release.TrySetResult(true);
                await Task.WhenAll(checking, changing, entering).WaitAsync(TestTimeout).ConfigureAwait(false);
                var saved = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(saved.IncomingServerAddress, Is.EqualTo(restoreBackup ? "a.example.test" : "b.example.test"));
                var scheduler = Scheduler(fixture.Core, saved);
                await scheduler.GetActionTask().WaitAsync(TestTimeout).ConfigureAwait(false);
                var current = probes.Last();
                int before = current.FolderReads;
                await fixture.Core.CheckForNewInboxMessagesAsync().WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(current.FolderReads, Is.EqualTo(before + 1));
            }
            finally
            {
                first.Release.TrySetResult(true);
                await Task.WhenAll(checking, changing, entering).WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        [Test]
        public async Task SourceTransitionDoesNotBlockAnotherAccount()
        {
            var probes = new ConcurrentQueue<SourceMailbox>();
            using var fixture = new CoreMailboxFixture(mailboxFactory: account =>
            {
                var probe = new SourceMailbox(account);
                probes.Enqueue(probe);
                return probe.Mailbox.Object;
            });
            var firstAccount = CreateAccount("held-source");
            firstAccount.IncomingServerAddress = "a.example.test";
            var otherAccount = CreateAccount("independent-source");
            await fixture.InitializeAsync(firstAccount, otherAccount).ConfigureAwait(false);
            await Task.WhenAll(Scheduler(fixture.Core, firstAccount).GetActionTask(), Scheduler(fixture.Core, otherAccount).GetActionTask()).WaitAsync(TestTimeout).ConfigureAwait(false);
            var first = probes.Last(x => x.Email.Equals(firstAccount.Email));
            var original = await fixture.Native.GetAccountAsync(firstAccount.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            var request = await fixture.Native.GetAccountAsync(firstAccount.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            request.IncomingServerAddress = "b.example.test";
            Volatile.Write(ref first.HoldNextFolderRead, 1);
            Task checking = fixture.Core.CheckForNewInboxMessagesAsync();
            Task changing = Task.CompletedTask;
            try
            {
                await first.Entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                int reads = 0;
                fixture.Storage.Setup(x => x.GetAccountAsync(firstAccount.Email, It.IsAny<CancellationToken>()))
                    .Returns((EmailAddress email, CancellationToken token) => Interlocked.Increment(ref reads) == 1
                        ? Task.FromResult(original)
                        : fixture.Native.GetAccountAsync(email, token));
                changing = fixture.Core.UpdateAccountAsync(request, OAuthUpdateMode.PreserveCurrent);
                var other = await fixture.Core.GetAccountServiceAsync(otherAccount.Email, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
                var probe = probes.Last(x => x.Email.Equals(otherAccount.Email));
                int before = probe.FolderReads;
                await other.UpdateFolderStructureAsync(CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(probe.FolderReads, Is.EqualTo(before + 1));
                Assert.That(changing.IsCompleted, Is.False);
                first.Release.TrySetResult(true);
                await Task.WhenAll(checking, changing).WaitAsync(TestTimeout).ConfigureAwait(false);
            }
            finally
            {
                first.Release.TrySetResult(true);
                await Task.WhenAll(checking, changing).WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        [TestCase(4)]
        [TestCase(5)]
        [TestCase(6)]
        [TestCase(7)]
        public async Task OnlyChangesToTheEffectiveIncomingSourceWaitForAnActiveCheck(int field)
        {
            SourceMailbox probe = null;
            using var fixture = new CoreMailboxFixture(mailboxFactory: account =>
            {
                probe = new SourceMailbox(account);
                return probe.Mailbox.Object;
            });
            var account = CreateAccount("source-identity");
            account.IncomingServerAddress = "a.example.test";
            account.AuthData = field == 7
                ? new OAuth2Data
                {
                    AuthAssistantId = "test-provider",
                    RefreshToken = "current-token"
                }
                : new BasicAuthData { Password = "source-password" };
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var original = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            var request = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            switch (field)
            {
                case 0:
                    request.IncomingServerAddress = "b.example.test";
                    break;
                case 1:
                    ++request.IncomingServerPort;
                    break;
                case 2:
                    request.IncomingMailProtocol = request.IncomingMailProtocol == MailProtocol.IMAP ? MailProtocol.POP3 : MailProtocol.IMAP;
                    break;
                case 3:
                    ((BasicAuthData)request.AuthData).IncomingLogin = "another-user";
                    break;
                case 4:
                    request.MessageFooter = "Updated signature";
                    break;
                case 5:
                    request.OutgoingServerAddress = "updated-smtp.example.test";
                    break;
                case 6:
                    ((BasicAuthData)request.AuthData).IncomingLogin = account.Email.Address;
                    break;
                case 7:
                    ((OAuth2Data)request.AuthData).RefreshToken = "a-detached-rotation-snapshot";
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(field));
            }
            int reads = 0;
            int writes = 0;
            fixture.Storage.Setup(x => x.GetAccountAsync(account.Email, It.IsAny<CancellationToken>()))
                .Returns((EmailAddress email, CancellationToken token) => Interlocked.Increment(ref reads) == 1
                    ? Task.FromResult(original)
                    : fixture.Native.GetAccountAsync(email, token));
            fixture.Storage.Setup(x => x.UpdateAccountAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()))
                .Returns((Account value, CancellationToken token) =>
                {
                    Interlocked.Increment(ref writes);
                    return fixture.Native.UpdateAccountAsync(value, token);
                });
            fixture.Storage.Setup(x => x.UpdateAccountAuthAsync(It.IsAny<Account>(), It.IsAny<CancellationToken>()))
                .Returns((Account value, CancellationToken token) =>
                {
                    Interlocked.Increment(ref writes);
                    return fixture.Native.UpdateAccountAuthAsync(value, token);
                });
            var first = probe;
            Volatile.Write(ref first.HoldNextFolderRead, 1);
            Task checking = fixture.Core.CheckForNewInboxMessagesAsync();
            Task changing = Task.CompletedTask;
            try
            {
                await first.Entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                changing = fixture.Core.UpdateAccountAsync(request, OAuthUpdateMode.PreserveCurrent);
                if (field < 4)
                {
                    Assert.That(writes, Is.Zero);
                    Assert.That(changing.IsCompleted, Is.False);
                }
                else
                {
                    await changing.WaitAsync(TestTimeout).ConfigureAwait(false);
                    Assert.That(writes, Is.EqualTo(1));
                    Assert.That(checking.IsCompleted, Is.False);
                }
                first.Release.TrySetResult(true);
                await Task.WhenAll(checking, changing).WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(writes, Is.EqualTo(1));
                Assert.That(first.HeldCompletions, Is.EqualTo(1));
            }
            finally
            {
                first.Release.TrySetResult(true);
                await Task.WhenAll(checking, changing).WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        [Test]
        public async Task PreparedPreviousSourceCannotPublishAfterTheTransition()
        {
            var entered = Signal();
            using var release = new ManualResetEventSlim(false);
            var probes = new ConcurrentQueue<SourceMailbox>();
            int factories = 0;
            using var fixture = new CoreMailboxFixture(mailboxFactory: account =>
            {
                if (Interlocked.Increment(ref factories) == 1)
                {
                    entered.TrySetResult(true);
                    if (!release.Wait(TestTimeout))
                    {
                        throw new TimeoutException("The previous source factory was not released.");
                    }
                }
                var probe = new SourceMailbox(account);
                probes.Enqueue(probe);
                return probe.Mailbox.Object;
            });
            await fixture.InitializeAsync().ConfigureAwait(false);
            var account = CreateAccount("prepared-source");
            account.IncomingServerAddress = "a.example.test";
            await fixture.Native.AddAccountAsync(account).WaitAsync(TestTimeout).ConfigureAwait(false);
            var original = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            var request = await fixture.Native.GetAccountAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false);
            request.IncomingServerAddress = "b.example.test";
            Task<IAccountService> first = Task.Run(() => fixture.Core.GetAccountServiceAsync(account.Email, CancellationToken.None));
            Task changing = Task.CompletedTask;
            Task<IAccountService> lookup = Task.FromResult<IAccountService>(null);
            try
            {
                await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                int reads = 0;
                fixture.Storage.Setup(x => x.GetAccountAsync(account.Email, It.IsAny<CancellationToken>()))
                    .Returns((EmailAddress email, CancellationToken token) => Interlocked.Increment(ref reads) == 1
                        ? Task.FromResult(original)
                        : fixture.Native.GetAccountAsync(email, token));
                changing = fixture.Core.UpdateAccountAsync(request, OAuthUpdateMode.PreserveCurrent);
                lookup = fixture.Core.GetAccountServiceAsync(account.Email, CancellationToken.None);
                Assert.That(changing.IsCompleted, Is.False);
                Assert.That(lookup.IsCompleted, Is.False);
                Assert.That(factories, Is.EqualTo(1));
                release.Set();
                await changing.WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(await first.WaitAsync(TestTimeout).ConfigureAwait(false), Is.SameAs(await lookup.WaitAsync(TestTimeout).ConfigureAwait(false)));
                Assert.That(probes.Count, Is.EqualTo(2));
                Assert.That(probes.First().Disposals, Is.EqualTo(1));
                Assert.That(probes.Last().Server, Is.EqualTo("b.example.test"));
            }
            finally
            {
                release.Set();
                await Task.WhenAll(first, changing, lookup).WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        private static async Task<string> AccessTokenAsync(ICredentialsProvider provider)
        {
            var credentials = (OAuth2Credentials)await provider.GetCredentialsAsync(new HashSet<string>()).WaitAsync(TestTimeout).ConfigureAwait(false);
            return credentials.AccessToken;
        }

        private sealed class SourceMailbox
        {
            internal readonly Mock<IMailBox> Mailbox = new Mock<IMailBox>();
            internal readonly string Server;
            internal readonly EmailAddress Email;
            internal readonly TaskCompletionSource<bool> Entered = Signal();
            internal readonly TaskCompletionSource<bool> Release = Signal();
            internal int HoldNextFolderRead;
            internal int HeldCompletions;
            internal int Disposals;
            internal int FolderReads;
            internal Func<Task> AfterHeldRead;

            internal SourceMailbox(Account account)
            {
                Server = account.IncomingServerAddress;
                Email = account.Email;
                var inbox = new Folder("INBOX", FolderAttributes.Inbox) { Account = account };
                var folder = new Folder(Server == "b.example.test" ? "NewServerFolder" : "OldServerFolder", FolderAttributes.None) { Account = account };
                Mailbox.Setup(x => x.HasFolderCounters).Returns(true);
                Mailbox.Setup(x => x.GetFoldersStructureAsync(It.IsAny<CancellationToken>())).Returns(async (CancellationToken token) =>
                {
                    Interlocked.Increment(ref FolderReads);
                    if (Interlocked.Exchange(ref HoldNextFolderRead, 0) != 0)
                    {
                        Entered.TrySetResult(true);
                        await Release.Task.ConfigureAwait(false);
                        if (AfterHeldRead != null)
                        {
                            await AfterHeldRead().ConfigureAwait(false);
                        }
                        Interlocked.Increment(ref HeldCompletions);
                    }
                    return (IList<Folder>)new List<Folder> { inbox, folder };
                });
                Mailbox.Setup(x => x.GetDefaultInboxFolderAsync(It.IsAny<CancellationToken>())).ReturnsAsync(inbox);
                Mailbox.Setup(x => x.GetMessagesAsync(It.IsAny<Folder>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                    .Returns((Folder value, int count, CancellationToken token) => Task.FromResult(Messages(value)));
                Mailbox.Setup(x => x.GetLaterMessagesAsync(It.IsAny<Folder>(), It.IsAny<int>(), It.IsAny<Message>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(Array.Empty<Message>());
                Mailbox.Setup(x => x.GetEarlierMessagesForSynchronizationAsync(It.IsAny<Folder>(), It.IsAny<int>(), It.IsAny<Message>(), It.IsAny<CancellationToken>()))
                    .Returns((Folder value, int count, Message from, CancellationToken token) => Task.FromResult<IReadOnlyList<Message>>(
                        value.FullName == "NewServerFolder" && from.Id > 42
                            ? Messages(value)
                            : Array.Empty<Message>()));
                Mailbox.Setup(x => x.Dispose()).Callback(() => Interlocked.Increment(ref Disposals));
            }

            private static IReadOnlyList<Message> Messages(Folder folder)
            {
                return folder.FullName == "NewServerFolder"
                    ? new[]
                    {
                        new Message
                        {
                            Id = 42,
                            Folder = folder,
                            Subject = "New server subject",
                            TextBody = "New server body"
                        }
                    }
                    : Array.Empty<Message>();
            }

        }
    }
}
