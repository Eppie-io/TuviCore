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
using NUnit.Framework;
using Tuvi.Core.Entities;
using Tuvi.Core.Impl;

namespace Tuvi.Core.Tests
{
    public class OwnedAccountServiceTests
    {
        [TestCase(null, "")]
        [TestCase("", null)]
        [TestCase("alice", "Alice")]
        [TestCase("alice", "bob")]
        public void SettingsSnapshotPreservesTheOriginalDecentralizedName(string originalName, string changedName)
        {
            var account = CreateAccount(originalName);
            var service = new OwnedAccountService(account);
            Assert.That(service.Matches(account), Is.True);

            account.SetDecentralizedName(changedName);
            Assert.That(service.Matches(account), Is.False);

            account.SetDecentralizedName(originalName);
            Assert.That(service.Matches(account), Is.True);
        }

        [TestCase(-1, "owner@eppie")]
        [TestCase(0, "owner@example.test")]
        [TestCase(-1, "owner@example.test")]
        public void SettingsSnapshotPreservesANameThatCannotBeAssignedAgain(int accountIndex, string address)
        {
            var account = CreateAccount("saved-name");
            account.DecentralizedAccountIndex = accountIndex;
            account.Email = new EmailAddress(address);
            Assert.Throws<ArgumentException>(() => account.SetDecentralizedName("saved-name"));

            var service = new OwnedAccountService(account);
            Assert.That(service.Matches(account), Is.True);

            var changed = CreateAccount("different-name");
            changed.DecentralizedAccountIndex = accountIndex;
            changed.Email = new EmailAddress(address);
            Assert.That(service.Matches(changed), Is.False);
        }

        private static Account CreateAccount(string name)
        {
            var account = new Account
            {
                Id = 1,
                Email = new EmailAddress("owner@eppie"),
                DecentralizedAccountIndex = 0
            };
            account.SetDecentralizedName(name);
            return account;
        }
    }
}
