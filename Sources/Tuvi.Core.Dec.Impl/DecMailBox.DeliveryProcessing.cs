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
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Tuvi.Core.DataStorage;
using Tuvi.Core.Entities;
using Tuvi.Core.Logging;

namespace Tuvi.Core.Dec.Impl
{
    internal partial class DecMailBox
    {
        private static readonly TimeSpan DeliveryRetryInterval = TimeSpan.FromSeconds(30);
        private async Task ProcessIncomingAsync(Folder folder, CancellationToken token)
        {
            await _deliveryProcessingGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                string[] discovered;
                try
                {
                    discovered = (await DeliveryTransport.ReadPendingAsync(token).ConfigureAwait(false)).Where(DecDeliveryReferenceValidation.IsValidEnvelopeHash).Distinct(StringComparer.Ordinal).ToArray();
                }
                catch (DecDiscoveryException error)
                {
                    this.Log().LogWarning(error, "DEC discovery is unavailable; processing persisted references.");
                    discovered = Array.Empty<string>();
                }
                string account = AccountSettings.Email.Address.ToUpperInvariant();
                var delivery = Storage as IDecDeliveryStorage;
                if (delivery != null)
                {
                    var receivedAtUtc = _utcNow();
                    foreach (string hash in discovered)
                    {
                        await delivery.AddIncomingDeliveryAsync(account, hash, receivedAtUtc, token).ConfigureAwait(false);
                    }
                }
                var hashes = delivery == null ? discovered :
                    (await delivery.ReadDueDeliveryReferencesAsync(account, _utcNow(), 64, token).ConfigureAwait(false)).Select(row => row.EnvelopeHash).ToArray();
                var trash = (await GetFoldersStructureAsync(token).ConfigureAwait(false)).FirstOrDefault(item => item.IsTrash);
                foreach (string hash in hashes)
                {
                    // Local reads and import transactions remain outside remote-object error handling.
                    bool exists = await Storage.IsDecMessageExistsAsync(AccountSettings.Email, folder.FullName, hash, token).ConfigureAwait(false)
                        || (trash != null && await Storage.IsDecMessageExistsAsync(AccountSettings.Email, trash.FullName, hash, token).ConfigureAwait(false));
                    if (exists)
                    {
                        if (delivery != null)
                        {
                            await delivery.MarkDeliveryImportedAsync(account, hash, token).ConfigureAwait(false);
                        }

                        continue;
                    }
                    Message message;
                    try
                    {
                        message = await LoadDeliveryMessageAsync(hash, token).ConfigureAwait(false);
                    }
                    catch (Exception error) when (error is DecDownloadException || error is DecObjectDecryptionException || error is JsonException || error is FormatException)
                    {
                        this.Log().LogWarning(error, "DEC object is temporarily unavailable. EnvelopeHash={EnvelopeHash}", hash);
                        if (delivery != null)
                        {
                            await delivery.DeferDeliveryAsync(account, hash, _utcNow().Add(DeliveryRetryInterval), token).ConfigureAwait(false);
                        }

                        continue;
                    }
                    message.Folder = folder;
                    var item = new DecMessage(hash, message);
                    if (delivery != null)
                    {
                        await delivery.ImportDecMessageAsync(AccountSettings.Email, item, token).ConfigureAwait(false);
                    }
                    else
                    {
                        await Storage.AddDecMessageAsync(AccountSettings.Email, item, token).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                _deliveryProcessingGate.Release();
            }
        }

        private async Task<Message> LoadDeliveryMessageAsync(string hash, CancellationToken token)
        {
            var envelopeBytes = await DecClient.GetAsync(hash, token).ConfigureAwait(false);
            var envelopeJson = await Protector.DecryptAsync(AccountSettings, envelopeBytes, token).ConfigureAwait(false);
            var envelope = JsonConvert.DeserializeObject<DecEnvelope>(envelopeJson);
            if (envelope is null || envelope.Version != 1 || !DecDeliveryReferenceValidation.IsValidEnvelopeHash(envelope.PayloadHash))
            {
                throw new DecObjectDecryptionException("Invalid encrypted envelope.");
            }

            var payloadBytes = await DecClient.GetAsync(envelope.PayloadHash, token).ConfigureAwait(false);
            var payloadJson = await Protector.DecryptAsync(AccountSettings, payloadBytes, token).ConfigureAwait(false);
            var raw = JsonConvert.DeserializeObject<DecMessageRaw>(payloadJson);
            if (raw is null || string.IsNullOrWhiteSpace(raw.From) || string.IsNullOrWhiteSpace(raw.To))
            {
                throw new DecObjectDecryptionException("Invalid encrypted message.");
            }

            try
            {
                return raw.ToMessage();
            }
            catch (ArgumentException error)
            {
                throw new DecObjectDecryptionException("Invalid encrypted message address.", error);
            }
        }
    }
}
