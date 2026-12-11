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
using System.Threading.Tasks;
using NUnit.Framework;
using Tuvi.Core.DataStorage.Tests.Infrastructure;
using Tuvi.Core.Entities;

namespace Tuvi.Core.DataStorage.Tests
{
    [NonParallelizable]
    public class DataStorageOAuthTests
    {
        private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);
        private string _path;
        private IDataStorage _storage;

        [SetUp]
        public async Task SetUpAsync()
        {
            _path = Path.Combine(Path.GetTempPath(), "TuviCore-oauth-" + Guid.NewGuid().ToString("N") + ".db");
            _storage = StorageTestAccess.Create(_path);
            await _storage.CreateAsync("oauth-storage").WaitAsync(Limit).ConfigureAwait(false);
        }

        [TearDown]
        public void TearDown()
        {
            _storage?.Dispose();
            foreach (var suffix in new[] { string.Empty, "-wal", "-shm", "-journal" })
            {
                File.Delete(_path + suffix);
            }
        }

        [Test]
        public async Task RefreshOnlyChangesTheTokenAndConfirmsAnAlreadySavedResult()
        {
            var account = CreateAccount();
            await _storage.AddAccountAsync(account).WaitAsync(Limit).ConfigureAwait(false);
            int authId = ((OAuth2Data)(await _storage.GetAccountAsync(account.Email).WaitAsync(Limit).ConfigureAwait(false)).AuthData).Id;
            var message = new Message
            {
                Id = 93,
                Folder = account.DefaultInboxFolder,
                Subject = "Preserved subject",
                TextBody = "Preserved body"
            };
            await _storage.AddMessageAsync(account.Email, message).WaitAsync(Limit).ConfigureAwait(false);
            Assert.That(await _storage.TryUpdateOAuthRefreshTokenAsync(account.Id, "test-provider", "original", "rotated").WaitAsync(Limit).ConfigureAwait(false), Is.True);
            Assert.That(await _storage.TryUpdateOAuthRefreshTokenAsync(account.Id, "test-provider", "original", "rotated").WaitAsync(Limit).ConfigureAwait(false), Is.True);
            var saved = await _storage.GetAccountAsync(account.Email).WaitAsync(Limit).ConfigureAwait(false);
            Assert.That(saved.MessageFooter, Is.EqualTo("Preserved signature"));
            Assert.That(saved.IncomingServerAddress, Is.EqualTo("preserved.example.test"));
            Assert.That(((OAuth2Data)saved.AuthData).RefreshToken, Is.EqualTo("rotated"));
            Assert.That(((OAuth2Data)saved.AuthData).Id, Is.EqualTo(authId));
            var retained = await _storage.GetMessageAsync(account.Email, account.DefaultInboxFolder.FullName, message.Id).WaitAsync(Limit).ConfigureAwait(false);
            Assert.That(retained.Subject, Is.EqualTo("Preserved subject"));
            Assert.That(retained.TextBody, Is.EqualTo("Preserved body"));
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        public async Task StaleRefreshCannotChangeAnotherAuthorization(int mismatch)
        {
            var account = CreateAccount();
            await _storage.AddAccountAsync(account).WaitAsync(Limit).ConfigureAwait(false);
            int originalId = account.Id;
            if (mismatch == 1)
            {
                ((OAuth2Data)account.AuthData).AuthAssistantId = "TEST-PROVIDER";
                await _storage.UpdateAccountAuthAsync(account).WaitAsync(Limit).ConfigureAwait(false);
            }
            else if (mismatch == 2)
            {
                await _storage.DeleteAccountAsync(account).WaitAsync(Limit).ConfigureAwait(false);
                account = CreateAccount();
                await _storage.AddAccountAsync(account).WaitAsync(Limit).ConfigureAwait(false);
                Assert.That(account.Id, Is.Not.EqualTo(originalId));
            }
            Assert.That(await _storage.TryUpdateOAuthRefreshTokenAsync(originalId, "test-provider", mismatch == 0 ? "stale" : "original", "obsolete").WaitAsync(Limit).ConfigureAwait(false), Is.False);
            var saved = await _storage.GetAccountAsync(account.Email).WaitAsync(Limit).ConfigureAwait(false);
            Assert.That(saved.Id, Is.EqualTo(account.Id));
            Assert.That(((OAuth2Data)saved.AuthData).RefreshToken, Is.EqualTo("original"));
            Assert.That(((OAuth2Data)saved.AuthData).AuthAssistantId, Is.EqualTo(mismatch == 1 ? "TEST-PROVIDER" : "test-provider"));
            Assert.That(saved.MessageFooter, Is.EqualTo("Preserved signature"));
        }

        [TestCase(0)]
        [TestCase(-1)]
        public async Task RefreshRequiresAPositiveSavedAccountId(int accountId)
        {
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _storage.TryUpdateOAuthRefreshTokenAsync(accountId, "test-provider", "original", "rotated").WaitAsync(Limit)).ConfigureAwait(false);
        }

        private static Account CreateAccount()
        {
            var account = new Account
            {
                Email = new EmailAddress("oauth@example.test"),
                IncomingServerAddress = "preserved.example.test",
                MessageFooter = "Preserved signature",
                AuthData = new OAuth2Data
                {
                    AuthAssistantId = "test-provider",
                    RefreshToken = "original"
                }
            };
            var inbox = new Folder("Inbox", FolderAttributes.Inbox) { Account = account };
            account.DefaultInboxFolder = inbox;
            account.FoldersStructure.Add(inbox);
            return account;
        }
    }
}
