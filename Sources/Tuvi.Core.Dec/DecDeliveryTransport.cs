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
using System.Threading;
using System.Threading.Tasks;
using Tuvi.Core.Entities;

namespace Tuvi.Core.Dec
{
    /// <summary>Account-bound delivery of encrypted-envelope references, independently of object storage.</summary>
    public interface IDecDeliveryTransport : IDisposable
    {
        /// <summary>Successful return means acceptance for delivery, not recipient receipt.
        /// Retrying an unknown publication result may create duplicates.</summary>
        Task SendAsync(string recipientPublicKey, string envelopeHash, CancellationToken cancellationToken = default);

        /// <summary>Returns references for this account; the same reference may be returned again.</summary>
        Task<IEnumerable<string>> ReadPendingAsync(CancellationToken cancellationToken = default);
    }

    /// <summary>Owned by Core, including connections, durable queues, reset and shutdown.</summary>
    public interface IDecDeliveryTransportFactory : IDisposable
    {
        /// <summary>Resumes previously accepted outgoing work after Core storage is opened, even with no source accounts.</summary>
        Task StartAsync(CancellationToken cancellationToken = default);

        IDecDeliveryTransport Create(Account account);

        /// <summary>Stops one account and releases its mailbox/key without stopping other accounts.</summary>
        Task CloseAccountAsync(Account account, CancellationToken cancellationToken = default);

        Task StopAsync();

        Task ResetAsync();
    }
}
