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

using Tuvi.Core.DataStorage;
using Tuvi.Core.Entities;
using Tuvi.Core.Utils;

namespace Tuvi.Core.Dec.Sbbs.Impl
{
    internal sealed class SbbsDeliveryTransportFactory(SbbsDeliveryOptions options, IDataStorage storage, IPublicKeyService keys, IDecStorageClient web) : IDecDeliveryTransportFactory
    {
        private readonly object _gate = new();
        private SbbsDeliveryTransport? _transport;
        private bool _stopping;
        private SbbsDeliveryTransport Get()
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_stopping, this);
                if (_transport is null)
                {
                    var identity = new EppieSbbsIdentityProvider(storage, keys);
                    _transport = new SbbsDeliveryTransport(options, storage, identity.GetIdentityAsync, identity.GetAddress);
                }
                return _transport;
            }
        }

        public Task StartAsync(CancellationToken cancellationToken = default) => Get().StartAsync(cancellationToken);

        public IDecDeliveryTransport Create(Account account) => Get().ForAccount(account, Tuvi.Core.Dec.Impl.MailBoxCreator.CreateWebDeliveryTransport(account, storage, web, keys));

        public Task CloseAccountAsync(Account account, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                return _transport?.CloseAccountAsync(account, cancellationToken) ?? Task.CompletedTask;
            }
        }

        public async Task StopAsync()
        {
            SbbsDeliveryTransport? transport;
            lock (_gate)
            {
                _stopping = true;
                transport = _transport;
            }
            if (transport is not null)
            {
                try
                {
                    await transport.StopAsync().ConfigureAwait(false);
                }
                catch (Exception error) when (transport.IsDrained)
                {
                    throw new DecDeliveryShutdownException("Delivery work stopped, but cleanup failed.", error);
                }
            }
        }

        public async Task ResetAsync()
        {
            await StopAsync().ConfigureAwait(false);
            lock (_gate)
            {
                _transport = null;
                _stopping = false;
            }
        }

        public void Dispose() => StopAsync().GetAwaiter().GetResult();
    }
}
