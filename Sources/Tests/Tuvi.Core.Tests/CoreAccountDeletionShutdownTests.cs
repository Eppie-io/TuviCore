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
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Tuvi.Core.DataStorage.Impl;
using Tuvi.Core.Entities;
using Tuvi.Core.Tests.Infrastructure;
using static Tuvi.Core.Tests.Infrastructure.CoreTestSupport;

namespace Tuvi.Core.Tests
{
    [NonParallelizable]
    public class CoreAccountDeletionShutdownTests
    {
        [TestCase(false)]
        [TestCase(true)]
        public async Task OneDeletionFailureDoesNotReleaseShutdownWhileAnotherDeletionIsActive(bool reset)
        {
            using var fixture = new CoreMailboxFixture();
            var first = CreateAccount("failed-deletion");
            var second = CreateAccount("held-deletion");
            await fixture.InitializeAsync(first, second).ConfigureAwait(false);
            await Task.WhenAll(Scheduler(fixture.Core, first).GetActionTask(), Scheduler(fixture.Core, second).GetActionTask()).WaitAsync(TestTimeout).ConfigureAwait(false);
            var firstEntered = Signal();
            var secondEntered = Signal();
            var releaseFirst = Signal();
            var releaseSecond = Signal();
            var failure = new IOException("The first deletion failed.");
            fixture.Storage.Setup(x => x.DeleteAccountAsync(It.IsAny<Account>(), CancellationToken.None))
                .Returns(async (Account value, CancellationToken token) =>
                {
                    if (value.Id == first.Id)
                    {
                        firstEntered.TrySetResult(true);
                        await releaseFirst.Task.ConfigureAwait(false);
                        throw failure;
                    }
                    secondEntered.TrySetResult(true);
                    await releaseSecond.Task.ConfigureAwait(false);
                    await fixture.Native.DeleteAccountAsync(value, token).ConfigureAwait(false);
                });
            Task failed = fixture.Core.DeleteAccountAsync(first, CancellationToken.None);
            Task held = fixture.Core.DeleteAccountAsync(second, CancellationToken.None);
            Task shutdown = Task.CompletedTask;
            try
            {
                await Task.WhenAll(firstEntered.Task, secondEntered.Task).WaitAsync(TestTimeout).ConfigureAwait(false);
                shutdown = reset ? fixture.Core.ResetApplicationAsync() : fixture.Core.BeginDispose();
                releaseFirst.TrySetResult(true);
                Assert.That(await Assert.ThrowsAsync<IOException>(() => failed.WaitAsync(TestTimeout)).ConfigureAwait(false), Is.SameAs(failure));
                Assert.That(shutdown.IsCompleted, Is.False);
                fixture.Storage.Verify(x => x.Dispose(), Times.Never);
                fixture.Security.Verify(x => x.ResetAsync(), Times.Never);
                releaseSecond.TrySetResult(true);
                await Task.WhenAll(held, shutdown).WaitAsync(TestTimeout).ConfigureAwait(false);
                fixture.Core.Dispose();
                fixture.Storage.Verify(x => x.Dispose(), Times.Once);
            }
            finally
            {
                releaseFirst.TrySetResult(true);
                releaseSecond.TrySetResult(true);
                try
                {
                    await failed.WaitAsync(TestTimeout).ConfigureAwait(false);
                }
                catch (IOException ex) when (ReferenceEquals(ex, failure))
                {
                }
                await Task.WhenAll(held, shutdown).WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task ConcurrentDeletionIsRejectedWhileShutdownWaitsForTheOwner(bool reset, bool failDeletion)
        {
            using var fixture = new CoreMailboxFixture();
            var account = CreateAccount("shutdown-deletion");
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var entered = Signal();
            var release = Signal();
            var order = new ConcurrentQueue<string>();
            var failure = new IOException("The accepted deletion failed.");
            fixture.Storage.Setup(x => x.DeleteAccountAsync(It.IsAny<Account>(), CancellationToken.None))
                .Returns(async (Account value, CancellationToken token) =>
                {
                    entered.TrySetResult(true);
                    await release.Task.ConfigureAwait(false);
                    if (failDeletion)
                    {
                        throw failure;
                    }
                    await fixture.Native.DeleteAccountAsync(value, token).ConfigureAwait(false);
                    order.Enqueue("sql");
                });
            fixture.Security.Setup(x => x.RemovePgpKeys(It.IsAny<Account>())).Callback(() => order.Enqueue("keys"));
            fixture.Core.AccountDeleted += (_, _) => order.Enqueue("notification");
            fixture.Security.Setup(x => x.ResetAsync()).Returns(async () =>
            {
                order.Enqueue("reset");
                await fixture.Native.ResetAsync().ConfigureAwait(false);
            });
            fixture.Storage.Setup(x => x.Dispose()).Callback(() =>
            {
                order.Enqueue("storage");
                fixture.Native.Dispose();
            });
            Task deletion = fixture.Core.DeleteAccountAsync(account, CancellationToken.None);
            Task shutdown = Task.CompletedTask;
            try
            {
                await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                var competing = fixture.Core.DeleteAccountAsync(CreateAccount("shutdown-deletion"), CancellationToken.None);
                Assert.That(competing.IsCompleted, Is.True);
                await Assert.ThrowsAsync<InvalidOperationException>(() => competing.WaitAsync(TestTimeout)).ConfigureAwait(false);
                fixture.Storage.Verify(x => x.DeleteAccountAsync(It.IsAny<Account>(), CancellationToken.None), Times.Once);
                shutdown = reset ? fixture.Core.ResetApplicationAsync() : fixture.Core.BeginDispose();
                Assert.That(shutdown.IsCompleted, Is.False);
                fixture.Storage.Verify(x => x.Dispose(), Times.Never);
                fixture.Security.Verify(x => x.ResetAsync(), Times.Never);
                release.TrySetResult(true);
                if (failDeletion)
                {
                    Assert.That(await Assert.ThrowsAsync<IOException>(() => deletion.WaitAsync(TestTimeout)).ConfigureAwait(false), Is.SameAs(failure));
                }
                else
                {
                    await deletion.WaitAsync(TestTimeout).ConfigureAwait(false);
                }
                await shutdown.WaitAsync(TestTimeout).ConfigureAwait(false);
                fixture.Core.Dispose();
                Assert.That(order.Last(), Is.EqualTo("storage"));
                if (failDeletion)
                {
                    Assert.That(order, Does.Not.Contain("keys"));
                    Assert.That(order, Does.Not.Contain("notification"));
                }
                else
                {
                    Assert.That(order.Take(3), Is.EqualTo(new[] { "sql", "keys", "notification" }));
                }
                if (reset)
                {
                    Assert.That(order, Does.Contain("reset"));
                }
                else
                {
                    using var reopened = DataStorageProvider.GetDataStorage(fixture.FilePath);
                    await reopened.OpenAsync("account-removal").WaitAsync(TestTimeout).ConfigureAwait(false);
                    Assert.That(await reopened.ExistsAccountWithEmailAddressAsync(account.Email).WaitAsync(TestTimeout).ConfigureAwait(false), Is.EqualTo(failDeletion));
                }
                fixture.Storage.Verify(x => x.Dispose(), Times.Once);
            }
            finally
            {
                release.TrySetResult(true);
                try
                {
                    await deletion.WaitAsync(TestTimeout).ConfigureAwait(false);
                }
                catch (IOException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
                await shutdown.WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task DeletionNotificationCannotJoinAlreadyStartedShutdown(bool reset)
        {
            using var fixture = new CoreMailboxFixture();
            var account = CreateAccount("deletion-reentry");
            await fixture.InitializeAndWaitAsync(account).ConfigureAwait(false);
            var entered = Signal();
            var attempted = Signal();
            using var callShutdown = new ManualResetEventSlim(false);
            using var release = new ManualResetEventSlim(false);
            fixture.Core.AccountDeleted += (_, _) =>
            {
                entered.TrySetResult(true);
                if (!callShutdown.Wait(TestTimeout))
                {
                    throw new TimeoutException("The shutdown reentry was not requested.");
                }
                try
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
                }
                finally
                {
                    attempted.TrySetResult(true);
                }
                if (!release.Wait(TestTimeout))
                {
                    throw new TimeoutException("The deletion notification was not released.");
                }
            };
            Task deletion = fixture.Core.DeleteAccountAsync(account, CancellationToken.None);
            Task shutdown = Task.CompletedTask;
            try
            {
                await entered.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                shutdown = reset ? fixture.Core.ResetApplicationAsync() : fixture.Core.BeginDispose();
                callShutdown.Set();
                await attempted.Task.WaitAsync(TestTimeout).ConfigureAwait(false);
                Assert.That(shutdown.IsCompleted, Is.False);
                fixture.Storage.Verify(x => x.Dispose(), Times.Never);
                release.Set();
                await Task.WhenAll(deletion, shutdown).WaitAsync(TestTimeout).ConfigureAwait(false);
            }
            finally
            {
                callShutdown.Set();
                release.Set();
                await Task.WhenAll(deletion, shutdown).WaitAsync(TestTimeout).ConfigureAwait(false);
            }
        }
    }
}
