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

using Tuvi.SBBS.Protocol;
using Tuvi.SBBS.Transport;

namespace Tuvi.Core.Dec.Sbbs.Impl
{
    internal static class SbbsDefaults
    {
        internal static readonly TimeSpan ServerRetention = TimeSpan.FromHours(12);
        internal static readonly TimeSpan HistoryWindow = ServerRetention;

        internal static SbbsDeliveryOptions Create(TimeProvider? timeProvider = null) => new()
        {
            Nodes = [new BeamNodeEndpoint("188.245.67.32", 8100)],
            InitialHistory = HistoryWindow,
            MiningThreads = 1,
            Session = new()
            {
                TimeProvider = timeProvider ?? TimeProvider.System,
                Connection = new()
                {
                    Network = new BeamNetworkProfile("mainnet", [
                "ed91a717313c6eb0e3f082411584d0da8f0c8af2a4ac01e5af1959e0ec4338bc",
                "6d622e615cfd29d0f8cdd9bdd73ca0b769c8661b29d7ba9c45856c96bc2ec5bc",
                "1ce8f721bf0c9fa7473795a97e365ad38bbc539aab821d6912d86f24e67720fc",
                "3eaab6ab65b65f94d4f195aad47ec97e2182195b7b612e0eec0b981c653635d7",
                "b5a8b6b3617812c0ea4efc2a37eec66cbf40bfb8a8eead0e07f9c26faf6fca5f",
                "1a68bdc7d7756bb4640f232b6dee4988238996364655112d421503afe45b09f8",
                "96df3f33ee02ad9e6db2b6276c50f8abccab00206bec085563a5cbdab66cfbbd"
                    ]),
                    ExpectedNodeId = Convert.FromHexString("a90b34658ac976a4e18e1d13ecd176a905b8eb507b852b5426bd6123cb5c1310"),
                    HandshakeTimeout = TimeSpan.FromSeconds(10),
                    OperationTimeout = TimeSpan.FromSeconds(30)
                }
            }
        };

    }
}
