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


using System.Security.Cryptography;

using Tuvi.SBBS.Cryptography;

using KeyDerivationLib;

using Tuvi.Core;
using Tuvi.Core.Entities;
using Tuvi.Core.Utils;

using TuviPgpLib;

namespace Tuvi.Core.Dec.Sbbs.Impl
{
    internal sealed class EppieSbbsIdentityProvider
    {
        private readonly IKeyStorage _storage;
        private readonly IPublicKeyService _keys;

        public EppieSbbsIdentityProvider(IKeyStorage storage, IPublicKeyService keys)
        {
            ArgumentNullException.ThrowIfNull(storage);
            ArgumentNullException.ThrowIfNull(keys);
            _storage = storage;
            _keys = keys;
        }

        public SbbsAddress GetAddress(string encodedPublicKey)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(encodedPublicKey);
            var point = _keys.Decode(encodedPublicKey).Q.Normalize();
            return SbbsAddress.FromPublicKey(point.AffineXCoord.GetEncoded());
        }

        public async Task<SbbsIdentity> GetIdentityAsync(Account account, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(account);
            // The master key is owned by Eppie storage. Dispose only the derived child and our copied bytes.
            var master = await _storage.GetMasterKeyAsync(cancellationToken).ConfigureAwait(false);
            using var child = account.Email.IsHybrid
                ? DerivationKeyFactory.CreatePrivateDerivationKey(master, account.GetKeyTag())
                : DerivationKeyFactory.CreatePrivateDerivationKeyBip44(master, account.GetCoinType(), account.DecentralizedAccountIndex, account.GetChannel(), account.GetKeyIndex());
            byte[] scalar = child.Scalar.ToArray();
            try
            {
                return new SbbsIdentity(SbbsPrivateKey.Import(scalar));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(scalar);
            }
        }
    }
}
