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
using System.Threading.Tasks;
using Tuvi.Core.Dec;

namespace Tuvi.Core.Impl
{
    public sealed partial class TuviMail
    {
        private readonly IDecDeliveryTransportFactory DeliveryTransportFactory;

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Shutdown propagates cleanup failures and retains shared resources until delivery confirms its work has drained.")]
        private async Task<bool> TryStopDeliveryAsync(List<Exception> failures)
        {
            if (DeliveryTransportFactory is null)
            {
                return true;
            }

            try
            {
                await DeliveryTransportFactory.StopAsync().ConfigureAwait(false);
                return true;
            }
            catch (DecDeliveryShutdownException error)
            {
                failures.Add(error);
                return true;
            }
            catch (Exception error)
            {
                failures.Add(error);
                return false;
            }
        }
    }
}
