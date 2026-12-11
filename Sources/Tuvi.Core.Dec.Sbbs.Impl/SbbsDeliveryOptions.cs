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

using Tuvi.SBBS.Client;
using Tuvi.SBBS.Transport;

namespace Tuvi.Core.Dec.Sbbs.Impl
{
    internal sealed class SbbsDeliveryOptions
    {
        public required SbbsSessionOptions Session { get; init; }
        public required IReadOnlyList<BeamNodeEndpoint> Nodes { get; init; }
        public TimeProvider TimeProvider => Session.TimeProvider;
        public TimeSpan InitialHistory { get; init; } = TimeSpan.FromHours(12);
        public int MiningThreads { get; init; } = 1;
        public TimeSpan WebListTimeout { get; init; } = TimeSpan.FromSeconds(5);
        public TimeSpan ReceiveWait { get; init; } = TimeSpan.FromSeconds(2);
        public TimeSpan ReceivePumpRestartInterval { get; init; } = TimeSpan.FromSeconds(1);
        public TimeSpan ReconnectDelay { get; init; } = TimeSpan.FromSeconds(1);

        internal void Validate()
        {
            ArgumentNullException.ThrowIfNull(Session);
            ArgumentNullException.ThrowIfNull(Nodes);
            ArgumentNullException.ThrowIfNull(Session.TimeProvider);
            ArgumentNullException.ThrowIfNull(Session.Connection);
            if (Nodes.Count == 0)
            {
                throw new ArgumentException("At least one internal SBBS endpoint is required.", nameof(Nodes));
            }

            foreach (var node in Nodes)
            {
                ArgumentNullException.ThrowIfNull(node);
            }

            if (Session.Connection.OperationTimeout > TimeSpan.FromHours(1))
            {
                throw new ArgumentOutOfRangeException(nameof(Session));
            }

            if (InitialHistory < TimeSpan.Zero || InitialHistory > TimeSpan.FromHours(12))
            {
                throw new ArgumentOutOfRangeException(nameof(InitialHistory));
            }

            if (MiningThreads is < 1 or > 16)
            {
                throw new ArgumentOutOfRangeException(nameof(MiningThreads));
            }

            if (WebListTimeout <= TimeSpan.Zero || WebListTimeout > TimeSpan.FromMinutes(1))
            {
                throw new ArgumentOutOfRangeException(nameof(WebListTimeout));
            }

            if (ReceiveWait < TimeSpan.Zero || ReceiveWait > TimeSpan.FromMinutes(1))
            {
                throw new ArgumentOutOfRangeException(nameof(ReceiveWait));
            }

            if (ReceivePumpRestartInterval <= TimeSpan.Zero || ReceivePumpRestartInterval > TimeSpan.FromHours(1))
            {
                throw new ArgumentOutOfRangeException(nameof(ReceivePumpRestartInterval));
            }

            if (ReconnectDelay <= TimeSpan.Zero || ReconnectDelay > TimeSpan.FromMinutes(1))
            {
                throw new ArgumentOutOfRangeException(nameof(ReconnectDelay));
            }
        }
    }
}
