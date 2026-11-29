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

namespace Tuvi.Core.Dec
{
    public enum DecPublicationOutcome
    {
        Rejected,
        Unknown,
        PartialPublication,
        LocalFinalizationFailed
    }

    /// <summary>Separates remote publication from local Sent/draft finalization. No automatic resend is safe.</summary>
    public sealed class DecPublicationException : DecException
    {
        public DecPublicationOutcome Outcome { get; }
        public int ConfirmedRecipientCount { get; }
        public DecPublicationException()
        {
        }

        public DecPublicationException(string message) : base(message)
        {
        }

        public DecPublicationException(string message, Exception innerException) : base(message, innerException)
        {
        }

        public DecPublicationException(DecPublicationOutcome outcome, int confirmedRecipientCount, string message, Exception innerException = null)
            : base(message, innerException)
        {
            Outcome = outcome;
            ConfirmedRecipientCount = confirmedRecipientCount;
        }
    }
}
