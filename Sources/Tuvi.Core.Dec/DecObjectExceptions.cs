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
using System.Globalization;

namespace Tuvi.Core.Dec
{
    /// <summary>A DEC object download failed. A missing status denotes transport failure or timeout.</summary>
    public sealed class DecDownloadException : DecException
    {
        public int? StatusCode { get; }

        public DecDownloadException()
        {
        }

        public DecDownloadException(string message) : base(message)
        {
        }

        public DecDownloadException(string message, Exception innerException) : base(message, innerException)
        {
        }

        public DecDownloadException(int statusCode)
            : base("DEC object download failed with HTTP status " + statusCode.ToString(CultureInfo.InvariantCulture) + ".")
        {
            StatusCode = statusCode;
        }
    }

    /// <summary>The downloaded DEC bytes could not be decoded with the account's available PGP keys.
    /// This does not prove permanent corruption: the storage client does not verify the opaque object hash.</summary>
    public sealed class DecObjectDecryptionException : DecException
    {
        public DecObjectDecryptionException()
        {
        }

        public DecObjectDecryptionException(string message) : base(message)
        {
        }

        public DecObjectDecryptionException(string message, Exception innerException) : base(message, innerException)
        {
        }
    }
}
