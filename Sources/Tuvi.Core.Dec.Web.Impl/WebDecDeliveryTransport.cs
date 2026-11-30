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
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Tuvi.Core.Dec
{
    public sealed class WebDecDeliveryTransport : IDecDeliveryTransport
    {
        private readonly IDecStorageClient _client;
        private readonly Func<CancellationToken, Task<string>> _ownMailbox;
        private readonly Func<string, string> _recipientMailbox;

        public WebDecDeliveryTransport(IDecStorageClient client, Func<CancellationToken, Task<string>> ownMailbox, Func<string, string> recipientMailbox)
        {
            _client = client ?? throw new ArgumentNullException(nameof(client));
            _ownMailbox = ownMailbox ?? throw new ArgumentNullException(nameof(ownMailbox));
            _recipientMailbox = recipientMailbox ?? throw new ArgumentNullException(nameof(recipientMailbox));
        }

        public async Task SendAsync(string recipientPublicKey, string envelopeHash, CancellationToken cancellationToken = default)
        {
            await _client.SendAsync(_recipientMailbox(recipientPublicKey), envelopeHash, cancellationToken).ConfigureAwait(false);
        }

        public async Task<IEnumerable<string>> ReadPendingAsync(CancellationToken cancellationToken = default)
        {
            var mailbox = await _ownMailbox(cancellationToken).ConfigureAwait(false);
            try
            {
                return await _client.ListAsync(mailbox, cancellationToken).ConfigureAwait(false) ?? Array.Empty<string>();
            }
            catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
            {
                throw new DecDiscoveryException("HTTPS reference discovery timed out.", error);
            }
            catch (Exception error) when (error is HttpRequestException || error is IOException || error is TimeoutException || error is JsonException)
            {
                throw new DecDiscoveryException("HTTPS reference discovery failed.", error);
            }
        }

        public void Dispose()
        {
            GC.SuppressFinalize(this);
        }
    }
}
