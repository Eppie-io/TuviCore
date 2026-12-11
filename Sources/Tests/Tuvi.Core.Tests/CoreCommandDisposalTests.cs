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
using System.Threading;
using System.Threading.Tasks;
using MailKit.Net.Imap;
using MailKit.Security;
using Moq;
using NUnit.Framework;
using Tuvi.Core.DataStorage;
using Tuvi.Core.Entities;
using Tuvi.Core.Mail;
using Tuvi.Core.Mail.Impl;
using static Tuvi.Core.Tests.Infrastructure.CoreTestSupport;

namespace Tuvi.Core.Tests
{
    [NonParallelizable]
    public class CoreCommandDisposalTests
    {
        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        public async Task UiDisposeWaitsForRealMailCommandWithoutPumpingItsContext(int suspension)
        {
            var entered = Signal();
            var release = Signal();
            var disposing = Signal();
            var finished = Signal();
            var account = CreateAccount("ui-command-" + Guid.NewGuid().ToString("N"));
            account.Id = 1;
            account.DefaultInboxFolder.Account = account;
            var storage = new Mock<IDataStorage>();
            storage.Setup(x => x.GetAccountAsync(account.Email, It.IsAny<CancellationToken>())).ReturnsAsync(account);
            var mailbox = new Mock<IMailBox>();
            var protocol = new Mock<ImapClient>();
            protocol.SetupGet(x => x.IsConnected).Returns(suspension != 1);
            protocol.SetupGet(x => x.IsAuthenticated).Returns(true);
            protocol.Setup(x => x.ConnectAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<SecureSocketOptions>(), It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    entered.TrySetResult(true);
                    await release.Task.ConfigureAwait(false);
                });
            using var mockedClient = protocol.Object;
            var mailService = new UiMailService(mockedClient);
            var command = new UiCommand(mailService, suspension == 2 ? async () =>
            {
                entered.TrySetResult(true);
                await release.Task.ConfigureAwait(false);
            }
            : () => Task.CompletedTask);
            mailbox.Setup(x => x.MarkMessagesAsReadAsync(It.IsAny<IEnumerable<Message>>(), It.IsAny<CancellationToken>()))
                .Returns((IEnumerable<Message> messages, CancellationToken token) => command.RunCommandAsync(account.Email.Address, token));
            using var core = CoreTestBase.CreateCore(storage.Object, mailbox.Object);
            var service = await core.GetAccountServiceAsync(account.Email, CancellationToken.None).WaitAsync(TestTimeout).ConfigureAwait(false);
            Task occupied = Task.CompletedTask;
            if (suspension == 0)
            {
                var blocker = new UiCommand(mailService, async () =>
                {
                    entered.TrySetResult(true);
                    await release.Task.ConfigureAwait(false);
                });
                occupied = Task.Run(() => blocker.RunCommandAsync(account.Email.Address, CancellationToken.None));
                await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
            }
            var context = new RecoverableContext();
            Task operation = Task.CompletedTask;
            var ui = new Thread(() =>
            {
                SynchronizationContext.SetSynchronizationContext(context);
                try
                {
                    operation = service.MarkMessagesAsReadAsync(new[] { new Message {
Id = 7,
Folder = account.DefaultInboxFolder
} });
                    disposing.TrySetResult(true);
                    core.Dispose();
                    finished.TrySetResult(true);
                }
#pragma warning disable CA1031 // The test observes every worker-thread failure through finished.
                catch (Exception exception)
                {
                    finished.TrySetException(exception);
                }
#pragma warning restore CA1031
                finally
                {
                    SynchronizationContext.SetSynchronizationContext(null);
                }
            })
            { IsBackground = true };
            try
            {
                ui.Start();
                await Task.WhenAll(entered.Task, disposing.Task).WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(finished.Task.IsCompleted, Is.False);
                mailbox.Verify(x => x.Dispose(), Times.Never);
                storage.Verify(x => x.Dispose(), Times.Never);
                release.TrySetResult(true);
                await finished.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                await Task.WhenAll(operation, occupied).WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(context.Posts, Is.Zero, "Accepted commands must finish without dispatching UI callbacks.");
                Assert.That(ui.Join(TestTimeout), Is.True);
                mailbox.Verify(x => x.Dispose(), Times.Once);
                storage.Verify(x => x.Dispose(), Times.Once);
            }
            finally
            {
                release.TrySetResult(true);
                context.DrainForCleanup();
                await finished.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                await Task.WhenAll(operation, occupied).WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(ui.Join(TestTimeout), Is.True, "The test must terminate its UI thread even when a continuation captured the context.");
                if (SynchronData.ServiceSemaphore.TryRemove(nameof(UiMailService) + account.Email.Address, out var semaphore))
                {
                    ((IDisposable)semaphore).Dispose();
                }
            }
        }

        private sealed class UiMailService : Tuvi.Core.Mail.Impl.Protocols.MailService
        {
            private readonly ImapClient _client;

            internal UiMailService(ImapClient client) : base("ui.example.test", 993, new Mock<ICredentialsProvider>().Object)
            {
                _client = client;
            }

            protected override MailKit.MailService Service => _client;
        }

        private sealed class UiCommand : Command<bool>
        {
            private readonly UiMailService _service;
            private readonly Func<Task> _execute;

            internal UiCommand(UiMailService service, Func<Task> execute)
            {
                _service = service;
                _execute = execute;
            }

            protected override Tuvi.Core.Mail.Impl.Protocols.MailService Service => _service;

            protected override async Task<bool> ExecuteAsync(CancellationToken cancellationToken)
            {
                await _execute().ConfigureAwait(false);
                return true;
            }
        }

        private sealed class RecoverableContext : SynchronizationContext
        {
            private readonly ConcurrentQueue<(SendOrPostCallback Callback, object State)> _callbacks = new ConcurrentQueue<(SendOrPostCallback, object)>();
            private int _drain;
            internal int Posts;

            public override void Post(SendOrPostCallback callback, object state)
            {
                Interlocked.Increment(ref Posts);
                _callbacks.Enqueue((callback, state));
                if (Volatile.Read(ref _drain) != 0)
                {
                    DrainForCleanup();
                }
            }

            internal void DrainForCleanup()
            {
                Volatile.Write(ref _drain, 1);
                while (_callbacks.TryDequeue(out var work))
                {
                    var callback = work;
                    ThreadPool.QueueUserWorkItem(_ => callback.Callback(callback.State));
                }
            }
        }
    }
}
