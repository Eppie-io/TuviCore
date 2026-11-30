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
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Tuvi.Core.DataStorage.Tests.Infrastructure;
using Tuvi.Core.Entities;

namespace Tuvi.Core.DataStorage.Tests
{
    [NonParallelizable]
    public class AtomicAccountDeletionTests
    {
        private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

        [TestCase(false)]
        [TestCase(true)]
        public async Task AccountDeletionRemovesCurrentFoldersMessagesAndOrphanDecRows(bool byEmail)
        {
            string path = Path.Combine(Path.GetTempPath(), "TuviCore-atomic-delete-" + Guid.NewGuid().ToString("N") + ".db");
            using var storage = StorageTestAccess.Create(path);
            try
            {
                await storage.CreateAsync("atomic-delete").WaitAsync(Limit).ConfigureAwait(false);
                var target = CreateAccount("account_%@example.test");
                var neighbor = CreateAccount("account_ab@example.test");
                await storage.AddAccountAsync(target).WaitAsync(Limit).ConfigureAwait(false);
                await storage.AddAccountAsync(neighbor).WaitAsync(Limit).ConfigureAwait(false);
                await StorageTestAccess.SeedProtonAsync(storage, target.Id, "Target Proton subject").WaitAsync(Limit).ConfigureAwait(false);
                await StorageTestAccess.SeedProtonAsync(storage, neighbor.Id, "Neighbor Proton subject").WaitAsync(Limit).ConfigureAwait(false);
                var snapshot = await storage.GetAccountAsync(target.Email).WaitAsync(Limit).ConfigureAwait(false);
                var late = new Folder("Late", FolderAttributes.None) { Account = target };
                target.FoldersStructure.Add(late);
                await storage.UpdateAccountFolderStructureAsync(target).WaitAsync(Limit).ConfigureAwait(false);
                var message = new Message
                {
                    Id = 9,
                    Folder = late,
                    Subject = "Late subject",
                    TextBody = "Late body"
                };
                message.From.Add(new EmailAddress("sender@example.test"));
                message.To.Add(target.Email);
                message.Attachments.Add(new Attachment
                {
                    FileName = "data.bin",
                    Data = new byte[] { 1, 2, 3 }
                });
                message.Protection.Type = MessageProtectionType.Signature;
                var signature = new SignatureInfo
                {
                    DigestAlgorithm = "sha256",
                    SignerEmail = "sender@example.test",
                    IsVerified = true
                };
                message.Protection.SignaturesInfo.Add(signature);
                await storage.AddMessageAsync(target.Email, message).WaitAsync(Limit).ConfigureAwait(false);
                var neighborMessage = new Message
                {
                    Id = 9,
                    Folder = neighbor.DefaultInboxFolder,
                    Subject = "Neighbor subject",
                    TextBody = "Neighbor body"
                };
                await storage.AddMessageAsync(neighbor.Email, neighborMessage).WaitAsync(Limit).ConfigureAwait(false);
                var dec = await storage.AddDecMessageAsync(target.Email, new DecMessage
                {
                    FolderName = "Missing",
                    Hash = "target",
                    MimeBody = new byte[] { 4, 5, 6 }
                }).WaitAsync(Limit).ConfigureAwait(false);
                var nullFolder = await storage.AddDecMessageAsync(target.Email, new DecMessage
                {
                    FolderName = null,
                    Hash = "null-folder",
                    MimeBody = new byte[] { 7, 8, 9 }
                }).WaitAsync(Limit).ConfigureAwait(false);
                var neighborDec = await storage.AddDecMessageAsync(neighbor.Email, new DecMessage
                {
                    FolderName = "Missing",
                    Hash = "neighbor",
                    MimeBody = new byte[] { 8, 6, 4 }
                }).WaitAsync(Limit).ConfigureAwait(false);
                Assert.That(snapshot.FoldersStructure.Select(x => x.FullName), Does.Not.Contain("Late"));
                if (byEmail)
                {
                    await storage.DeleteAccountByEmailAsync(target.Email).WaitAsync(Limit).ConfigureAwait(false);
                }
                else
                {
                    await storage.DeleteAccountAsync(snapshot).WaitAsync(Limit).ConfigureAwait(false);
                }
                var counts = await StorageTestAccess.ReadAsync(storage, connection => new[]
                {
                    connection.ExecuteScalar<int>("SELECT COUNT(*) FROM Account WHERE Id = ?", target.Id),
                    connection.ExecuteScalar<int>("SELECT COUNT(*) FROM Folder WHERE AccountId = ?", target.Id),
                    connection.ExecuteScalar<int>("SELECT COUNT(*) FROM Message WHERE Pk = ?", message.Pk),
                    connection.ExecuteScalar<int>("SELECT COUNT(*) FROM Attachment WHERE MessageId = ?", message.Pk),
                    connection.ExecuteScalar<int>("SELECT COUNT(*) FROM MessageEmailAddress WHERE Message = ?", message.Pk),
                    connection.ExecuteScalar<int>("SELECT COUNT(*) FROM MessageContact WHERE MessageId = ?", message.Pk),
                    connection.ExecuteScalar<int>("SELECT COUNT(*) FROM ProtectionInfo WHERE MessageId = ?", message.Pk),
                    connection.ExecuteScalar<int>("SELECT COUNT(*) FROM SignatureInfo WHERE Id = ?", signature.Id),
                    connection.ExecuteScalar<int>("SELECT COUNT(*) FROM DecMessage WHERE Id IN (?, ?)", dec.Id, nullFolder.Id),
                    connection.ExecuteScalar<int>("SELECT COUNT(*) FROM BasicAuthData WHERE AccountId = ?", target.Id)
                }).WaitAsync(Limit).ConfigureAwait(false);
                Assert.That(counts, Is.All.Zero);
                Assert.That(await StorageTestAccess.ProtonCountsAsync(storage, target.Id).WaitAsync(Limit).ConfigureAwait(false), Is.All.Zero);
                Assert.That(await StorageTestAccess.ProtonCountsAsync(storage, neighbor.Id).WaitAsync(Limit).ConfigureAwait(false), Is.All.EqualTo(1));
                var protonMessages = await ((Tuvi.Proton.IStorage)storage).GetMessagesAsync(neighbor.Id, "shared-label", 0, true, 10).WaitAsync(Limit).ConfigureAwait(false);
                Assert.That(protonMessages.Single().Subject, Is.EqualTo("Neighbor Proton subject"));
                var saved = await storage.GetMessageAsync(neighbor.Email, neighbor.DefaultInboxFolder.FullName, neighborMessage.Id).WaitAsync(Limit).ConfigureAwait(false);
                Assert.That(saved.Subject, Is.EqualTo("Neighbor subject"));
                Assert.That(saved.TextBody, Is.EqualTo("Neighbor body"));
                Assert.That((await storage.GetDecMessagesAsync(neighbor.Email, new Folder("Missing", FolderAttributes.None), 0).WaitAsync(Limit).ConfigureAwait(false)).Single().MimeBody, Is.EqualTo(neighborDec.MimeBody));
            }
            finally
            {
                storage.Dispose();
                foreach (var suffix in new[] { string.Empty, "-wal", "-shm", "-journal" })
                {
                    File.Delete(path + suffix);
                }
            }
        }

        private static Account CreateAccount(string address)
        {
            var account = new Account
            {
                Email = new EmailAddress(address),
                AuthData = new BasicAuthData { Password = "test-password" }
            };
            var inbox = new Folder("Inbox", FolderAttributes.Inbox) { Account = account };
            account.DefaultInboxFolder = inbox;
            account.FoldersStructure.Add(inbox);
            return account;
        }
    }
}
