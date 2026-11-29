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
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Tuvi.Core.Dec.Names;

[assembly: InternalsVisibleTo("Tuvi.Dec.Web.Impl.Tests")]

namespace Tuvi.Core.Dec.Web.Impl
{
    internal class WebDecStorageClient : IDecStorageClient
    {
        private readonly string Url;
        private readonly HttpClient _httpClient;
        private bool _disposedValue;

        private sealed class ClaimRequest
        {
            public string NameCanonical { get; set; }
            public string PublicKey { get; set; }
            public string Signature { get; set; }
        }

        public WebDecStorageClient(string url)
        {
            Url = url;
            _httpClient = new HttpClient();
        }

        internal WebDecStorageClient(string url, HttpMessageHandler handler)
        {
            Url = url;
            _httpClient = new HttpClient(handler, disposeHandler: true);
        }

        private static string Escape(string value) => System.Uri.EscapeDataString(value ?? string.Empty);

        public async Task<string> SendAsync(string address, string hash, CancellationToken cancellationToken)
        {
            var uri = $"{Url}/send?address={Escape(address)}&hash={Escape(hash)}&code=testnet";
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    deadline.CancelAfter(_httpClient.Timeout);
                    using (var response = await _httpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false))
                    {
                        if (!response.IsSuccessStatusCode)
                        {
                            throw new DecPublicationException(DecPublicationOutcome.Rejected, 0,
                                                        "HTTPS reference publication was rejected with status " + ((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture) + ".");
                        }
                        // Read the complete acknowledgement, while retaining a known HTTP refusal even if its body is lost.
                        using (var body = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        {
                            using (var buffer = new MemoryStream())
                            {
                                await body.CopyToAsync(buffer, 81920, deadline.Token).ConfigureAwait(false);
                                return Encoding.UTF8.GetString(buffer.ToArray());
                            }
                        }
                    }
                }
            }
            catch (Exception error) when (error is HttpRequestException || error is IOException || error is OperationCanceledException)
            {
                throw new DecPublicationException(DecPublicationOutcome.Unknown, 0,
                    "The HTTPS publication result is unknown. The recipient may already have the reference. Do not resend automatically.", error);
            }
        }

        public async Task<IEnumerable<string>> ListAsync(string address, CancellationToken cancellationToken)
        {
            var uri = $"{Url}/list?address={Escape(address)}&code=testnet";
            using (var response = await _httpClient.GetAsync(uri, cancellationToken).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                var list = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                return JsonSerializer.Deserialize<IEnumerable<string>>(list);
            }
        }

        public async Task<byte[]> GetAsync(string hash, CancellationToken cancellationToken)
        {
            var uri = $"{Url}/get?hash={Escape(hash)}&code=testnet";
            try
            {
                using (var response = await _httpClient.GetAsync(uri, cancellationToken).ConfigureAwait(false))
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        // Preserve status on netstandard2.0, where HttpRequestException has no StatusCode property.
                        // Even 404 is a retryable observation, not proof that an opaque object hash is permanently absent.
                        throw new DecDownloadException((int)response.StatusCode);
                    }
                    return await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new DecDownloadException("DEC object download timed out.", ex);
            }
            catch (HttpRequestException ex)
            {
                throw new DecDownloadException("DEC object download failed.", ex);
            }
            catch (IOException ex)
            {
                throw new DecDownloadException("DEC object download failed.", ex);
            }
        }

        public async Task<string> PutAsync(byte[] data, CancellationToken cancellationToken)
        {
            using (var dataContent = new ByteArrayContent(data))
            using (var formData = new MultipartFormDataContent())
            {
                formData.Add(dataContent, "data", "data");

                using (var response = await _httpClient.PostAsync($"{Url}/put?code=testnet", formData, cancellationToken).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                }
            }
        }

        public async Task<string> ClaimNameAsync(string name, string publicKey, string signature, CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(name))
            {
                throw new System.ArgumentException("Name is empty.", nameof(name));
            }

            if (string.IsNullOrEmpty(publicKey))
            {
                throw new System.ArgumentException("Public key is empty.", nameof(publicKey));
            }

            if (string.IsNullOrEmpty(signature))
            {
                throw new System.ArgumentException("Signature is empty.", nameof(signature));
            }

            var req = new ClaimRequest
            {
                NameCanonical = NameClaim.CanonicalizeName(name),
                PublicKey = publicKey,
                Signature = signature
            };

            var json = JsonSerializer.Serialize(req);
            using (var content = new StringContent(json, Encoding.UTF8, "application/json"))
            using (var response = await _httpClient.PostAsync($"{Url}/claim?code=testnet", content, cancellationToken).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            }
        }

        public async Task<string> GetAddressByNameAsync(string name, CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(name))
            {
                throw new System.ArgumentException("Name is empty.", nameof(name));
            }

            var url = $"{Url}/address?name={Escape(name)}&code=testnet";
            return await GetStringWithCancellationAsync(url, cancellationToken).ConfigureAwait(false);
        }

        private async Task<string> GetStringWithCancellationAsync(string url, CancellationToken cancellationToken)
        {
            using (var response = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            }
        }

        protected virtual void Dispose(bool disposing)
        {
            if (_disposedValue)
            {
                return;
            }

            if (disposing)
            {
                _httpClient?.Dispose();
            }

            _disposedValue = true;
        }

        public void Dispose()
        {
            Dispose(disposing: true);
            System.GC.SuppressFinalize(this);
        }
    }
}
