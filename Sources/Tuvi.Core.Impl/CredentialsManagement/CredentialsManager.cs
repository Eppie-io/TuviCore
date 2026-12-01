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
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Tuvi.Core.DataStorage;
using Tuvi.Core.Entities;

namespace Tuvi.Core.Impl.CredentialsManagement
{
    public static class CredentialsManagerCreator
    {
        public static ICredentialsManager GetCredentialsProvider(IDataStorage storage, ITokenRefresher tokenRefresher)
        {
            return new CredentialsManager(storage, tokenRefresher);
        }
    }

    internal class CredentialsManager : ICredentialsManager, IDisposable
    {
        private readonly ITokenRefresher _tokenRefresher;
        private readonly IDataStorage _storage;
        private readonly object _authorizationLock = new object();
        private readonly List<SemaphoreSlim> _authorizationGates = new List<SemaphoreSlim>();
        private readonly ConditionalWeakTable<Account, OAuthAuthorization> _authorizations = new ConditionalWeakTable<Account, OAuthAuthorization>();
        private readonly Dictionary<EmailAddress, OAuthAuthorization> _acceptedAuthorizations = new Dictionary<EmailAddress, OAuthAuthorization>();
        private readonly List<OAuthAuthorization> _validatedAuthorizations = new List<OAuthAuthorization>();
        private readonly List<WeakReference<OAuthAuthorization>> _knownAuthorizations = new List<WeakReference<OAuthAuthorization>>();
        private readonly List<TokenResolver> _resolvers = new List<TokenResolver>();
        private bool disposedValue;

        internal CredentialsManager(IDataStorage storage, ITokenRefresher tokenRefresher)
        {
            _tokenRefresher = tokenRefresher;
            _storage = storage;
        }

        public ICredentialsProvider CreateCredentialsProvider(Account account)
        {
            ICredentialsProvider provider = null;
            switch (account?.AuthData)
            {
                case ProtonAuthData protonData:

                    provider = new ProtonCredentialsProvider()
                    {
                        Credentials = new ProtonCredentials()
                        {
                            UserName = account.Email.Address,
                            UserId = protonData.UserId,
                            RefreshToken = protonData.RefreshToken,
                            SaltedPassword = protonData.SaltedPassword
                        }
                    };
                    break;
            }

            return provider;
        }

        public ICredentialsProvider CreateIncomingCredentialsProvider(Account account)
        {
            ICredentialsProvider provider = null;
            switch (account?.AuthData)
            {
                case BasicAuthData basicAuthData:
                    {
                        BasicCredentials basicCredentials = null;

                        basicCredentials = CreateIncomingBasicCredentials(account, basicAuthData);

                        provider = new BasicCredentialsProvider()
                        {
                            BasicCredentials = basicCredentials
                        };
                        break;
                    }

                case OAuth2Data data:
                    {
                        provider = CreateOAuth2CredentialsProvider(account, data);

                        break;
                    }
            }

            return provider;
        }

        public ICredentialsProvider CreateOutgoingCredentialsProvider(Account account)
        {
            ICredentialsProvider provider = null;
            switch (account?.AuthData)
            {
                case BasicAuthData basicAuthData:
                    {
                        BasicCredentials basicCredentials = null;
                        basicCredentials = CreateOutgoingBasicCredentials(account, basicAuthData);

                        provider = new BasicCredentialsProvider()
                        {
                            BasicCredentials = basicCredentials
                        };
                        break;
                    }

                case OAuth2Data data:
                    {
                        provider = CreateOAuth2CredentialsProvider(account, data);

                        break;
                    }
            }

            return provider;
        }

        private static BasicCredentials CreateIncomingBasicCredentials(Account account, BasicAuthData basicAuthData)
        {
            BasicCredentials basicCredentials;
            if (string.IsNullOrEmpty(basicAuthData.IncomingLogin))
            {
                basicCredentials = new BasicCredentials()
                {
                    UserName = account.Email.Address,
                    Password = basicAuthData.Password
                };
            }
            else
            {
                basicCredentials = new BasicCredentials()
                {
                    UserName = basicAuthData.IncomingLogin,
                    Password = basicAuthData.IncomingPassword
                };
            }

            return basicCredentials;
        }

        private static BasicCredentials CreateOutgoingBasicCredentials(Account account, BasicAuthData basicAuthData)
        {
            BasicCredentials basicCredentials;
            if (string.IsNullOrEmpty(basicAuthData.OutgoingLogin))
            {
                basicCredentials = new BasicCredentials()
                {
                    UserName = account.Email.Address,
                    Password = basicAuthData.Password
                };
            }
            else
            {
                basicCredentials = new BasicCredentials()
                {
                    UserName = basicAuthData.OutgoingLogin,
                    Password = basicAuthData.OutgoingPassword
                };
            }

            return basicCredentials;
        }

        private ICredentialsProvider CreateOAuth2CredentialsProvider(Account account, OAuth2Data data)
        {
            // Constructing an unused mailbox must not accept its authorization snapshot.
            return new OAuth2CredentialsProvider(this, account, GetAuthorization(account, data));
        }

        private OAuthAuthorization GetAuthorization(Account account, OAuth2Data data)
        {
            if (account.Email == null)
            {
                throw new ArgumentNullException(nameof(account));
            }
            if (string.IsNullOrWhiteSpace(data.AuthAssistantId))
            {
                throw new ArgumentException("The authentication assistant is required.", nameof(data));
            }
            if (string.IsNullOrWhiteSpace(data.RefreshToken))
            {
                throw new ArgumentException("The refresh token is required.", nameof(data));
            }
            lock (_authorizationLock)
            {
                CheckDisposedLocked();
                if (_authorizations.TryGetValue(account, out var authorization) && (account.Id == 0 || authorization.AccountId == account.Id) && authorization.Matches(data))
                {
                    return authorization;
                }
                if (_acceptedAuthorizations.TryGetValue(account.Email, out var accepted) && accepted.AccountId == account.Id && accepted.Matches(data))
                {
                    authorization = accepted;
                }
                else
                {
                    authorization = null;
                    for (int i = _knownAuthorizations.Count - 1; i >= 0; --i)
                    {
                        if (!_knownAuthorizations[i].TryGetTarget(out var known))
                        {
                            _knownAuthorizations.RemoveAt(i);
                        }
                        else if (known.AccountId == account.Id && known.Email.Equals(account.Email) && known.Matches(data))
                        {
                            authorization = known;
                            break;
                        }
                    }
                    if (authorization == null)
                    {
                        authorization = new OAuthAuthorization(account, data);
                        _knownAuthorizations.Add(new WeakReference<OAuthAuthorization>(authorization));
                    }
                }
                _authorizations.Remove(account);
                _authorizations.Add(account, authorization);
                return authorization;
            }
        }

        internal void AcceptAccount(Account account, bool replaceExisting = false)
        {
            if (!(account.AuthData is OAuth2Data data))
            {
                return;
            }
            var authorization = GetAuthorization(account, data);
            lock (_authorizationLock)
            {
                CheckDisposedLocked();
                if (replaceExisting)
                {
                    for (int i = _validatedAuthorizations.Count - 1; i >= 0; --i)
                    {
                        var pending = _validatedAuthorizations[i];
                        if (pending.AccountId == account.Id && pending.Email.Equals(account.Email) && pending.Matches(data))
                        {
                            pending.Accepted = true;
                            _validatedAuthorizations.RemoveAt(i);
                        }
                    }
                }
                AcceptAuthorizationLocked(authorization, replaceExisting);
            }
        }

        internal void RestoreAccountAuthorization(Account account)
        {
            if (!(account.AuthData is OAuth2Data data))
            {
                return;
            }
            lock (_authorizationLock)
            {
                CheckDisposedLocked();
                if (_acceptedAuthorizations.TryGetValue(account.Email, out var current) && current.AccountId == account.Id && current.MatchesCurrent(data))
                {
                    current.PersistedRefreshToken = data.RefreshToken;
                    return;
                }
                // Restoring an initial token must also discard the cache of its later rotation.
                var restored = new OAuthAuthorization(account, data) { Accepted = true };
                _knownAuthorizations.Add(new WeakReference<OAuthAuthorization>(restored));
                _acceptedAuthorizations[account.Email] = restored;
                _authorizations.Remove(account);
                _authorizations.Add(account, restored);
            }
        }

        internal OAuthAuthorization GetLoginAuthorization(Account account)
        {
            return GetAuthorization(account, (OAuth2Data)account.AuthData);
        }

        internal async Task<OAuthLoginAcceptance> LockLoginAsync(OAuthAuthorization authorization, CancellationToken cancellationToken)
        {
            SemaphoreSlim gate;
            lock (_authorizationLock)
            {
                CheckDisposedLocked();
                gate = GetAuthorizationGateLocked(authorization);
            }
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                lock (_authorizationLock)
                {
                    CheckDisposedLocked();
                    return new OAuthLoginAcceptance(this, authorization, gate);
                }
            }
            catch
            {
                gate.Release();
                throw;
            }
        }

        private SemaphoreSlim GetAuthorizationGateLocked(OAuthAuthorization authorization)
        {
            if (authorization.Gate == null)
            {
                authorization.Gate = new SemaphoreSlim(1);
                _authorizationGates.Add(authorization.Gate);
            }
            return authorization.Gate;
        }

        internal sealed class OAuthLoginAcceptance : IDisposable
        {
            private readonly CredentialsManager _owner;
            private readonly OAuthAuthorization _authorization;
            private readonly bool _wasPending;
            private SemaphoreSlim _gate;
            internal OAuth2Data Data { get; }

            internal OAuthLoginAcceptance(CredentialsManager owner, OAuthAuthorization authorization, SemaphoreSlim gate)
            {
                _owner = owner;
                _authorization = authorization;
                _wasPending = !authorization.Accepted;
                _gate = gate;
                Data = new OAuth2Data
                {
                    AccountId = authorization.AccountId,
                    AuthAssistantId = authorization.MailService,
                    RefreshToken = authorization.RefreshToken
                };
            }

            internal void Commit(int accountId)
            {
                lock (_owner._authorizationLock)
                {
                    _owner.CheckDisposedLocked();
                    if (accountId <= 0 || (_authorization.AccountId != 0 && _authorization.AccountId != accountId))
                    {
                        throw new AccountIsNotExistInDatabaseException();
                    }
                    _authorization.AccountId = accountId;
                    Data.AccountId = accountId;
                    if (_wasPending && _authorization.Resolver != null)
                    {
                        // New credentials start from the committed refresh token, while retaining this login's gate.
                        _authorization.Resolver.Dispose();
                        _owner._resolvers.Remove(_authorization.Resolver);
                        _authorization.Resolver = null;
                    }
                    _authorization.PersistedRefreshToken = Data.RefreshToken;
                    _authorization.Accepted = true;
                    _owner._acceptedAuthorizations[_authorization.Email] = _authorization;
                    _owner._validatedAuthorizations.Remove(_authorization);
                }
            }

            public void Dispose()
            {
                Interlocked.Exchange(ref _gate, null)?.Release();
            }
        }

        private OAuthAuthorization AcceptAuthorizationLocked(OAuthAuthorization authorization, bool replaceExisting)
        {
            if (!_acceptedAuthorizations.TryGetValue(authorization.Email, out var accepted) ||
                accepted.AccountId != authorization.AccountId || (replaceExisting && !accepted.Matches(authorization)))
            {
                accepted = authorization;
                accepted.PersistedRefreshToken = authorization.RefreshToken;
                _acceptedAuthorizations[authorization.Email] = accepted;
            }
            authorization.Accepted = true;
            accepted.Accepted = true;
            return accepted;
        }

        private OAuthAuthorization SelectAuthorizationLocked(OAuthAuthorization authorization)
        {
            CheckDisposedLocked();
            if (_acceptedAuthorizations.TryGetValue(authorization.Email, out var accepted) &&
                accepted.AccountId == authorization.AccountId && (authorization.Accepted || accepted.Matches(authorization)))
            {
                authorization.Accepted = true;
                return accepted;
            }
            if (authorization.Accepted)
            {
                throw new AccountIsNotExistInDatabaseException();
            }
            return authorization;
        }

        private async Task<string> GetAccessTokenAsync(Account account, OAuthAuthorization authorization, CancellationToken cancellationToken)
        {
            lock (_authorizationLock)
            {
                CheckDisposedLocked();
            }
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Account stored = null;
                try
                {
                    stored = await _storage.GetAccountAsync(authorization.Email, cancellationToken).ConfigureAwait(false);
                }
                catch (AccountIsNotExistInDatabaseException)
                {
                    // Login validation can precede saving the account.
                    lock (_authorizationLock)
                    {
                        if (authorization.Accepted)
                        {
                            throw;
                        }
                    }
                }
                OAuthAuthorization selected;
                lock (_authorizationLock)
                {
                    if (authorization.AccountId == 0 && stored != null)
                    {
                        authorization.AccountId = stored.Id;
                    }
                    selected = SelectAuthorizationLocked(authorization);
                    if (!authorization.Accepted && stored?.AuthData is OAuth2Data storedData &&
                        stored.Id == authorization.AccountId && authorization.Matches(storedData))
                    {
                        selected = AcceptAuthorizationLocked(authorization, replaceExisting: false);
                        if (ReferenceEquals(selected, authorization))
                        {
                            selected.PersistedRefreshToken = storedData.RefreshToken;
                        }
                    }
                    GetAuthorizationGateLocked(selected);
                }
                await selected.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    lock (_authorizationLock)
                    {
                        if (!ReferenceEquals(SelectAuthorizationLocked(authorization), selected))
                        {
                            continue;
                        }
                        if (selected.Resolver == null)
                        {
                            selected.Resolver = new TokenResolver(_tokenRefresher);
                            selected.Resolver.AddOrUpdateToken(selected.Email, selected.MailService, selected.RefreshToken);
                            _resolvers.Add(selected.Resolver);
                        }
                    }
                    string previousRefreshToken = selected.PersistedRefreshToken;
                    var result = await selected.Resolver.GetAccessTokenAsync(selected.Email, cancellationToken).ConfigureAwait(false);
                    lock (_authorizationLock)
                    {
                        selected.RefreshToken = result.refreshToken;
                        if (!ReferenceEquals(SelectAuthorizationLocked(authorization), selected))
                        {
                            continue;
                        }
                    }
                    if (selected.Accepted)
                    {
                        if (!string.Equals(previousRefreshToken, result.refreshToken, StringComparison.Ordinal))
                        {
                            bool persisted = await _storage.TryUpdateOAuthRefreshTokenAsync(selected.AccountId, selected.MailService,
                                previousRefreshToken, result.refreshToken, CancellationToken.None).ConfigureAwait(false);
                            if (!persisted)
                            {
                                var current = await _storage.GetAccountAsync(selected.Email, cancellationToken).ConfigureAwait(false);
                                if (!(current.AuthData is OAuth2Data currentData))
                                {
                                    throw new AuthenticationException(selected.Email, "The OAuth authorization was replaced.", null);
                                }
                                lock (_authorizationLock)
                                {
                                    if (ReferenceEquals(_acceptedAuthorizations[selected.Email], selected))
                                    {
                                        var replacement = GetAuthorization(current, currentData);
                                        replacement.Accepted = true;
                                        replacement.PersistedRefreshToken = currentData.RefreshToken;
                                        _acceptedAuthorizations[selected.Email] = replacement;
                                    }
                                }
                                continue;
                            }
                            lock (_authorizationLock)
                            {
                                selected.PersistedRefreshToken = result.refreshToken;
                            }
                        }
                        lock (_authorizationLock)
                        {
                            if (!ReferenceEquals(SelectAuthorizationLocked(authorization), selected))
                            {
                                continue;
                            }
                        }
                    }
                    else if (account.AuthData is OAuth2Data pendingData)
                    {
                        // Keep an unaccepted login local, including a refresh returned during validation.
                        pendingData.RefreshToken = result.refreshToken;
                        lock (_authorizationLock)
                        {
                            if (!_validatedAuthorizations.Contains(selected))
                            {
                                _validatedAuthorizations.Add(selected);
                            }
                        }
                    }
                    return result.accessToken;
                }
                finally
                {
                    selected.Gate.Release();
                }
            }
        }

        internal sealed class OAuthAuthorization
        {
            internal readonly EmailAddress Email;
            internal int AccountId;
            internal readonly string MailService;
            private readonly string _initialRefreshToken;
            internal string RefreshToken;
            internal string PersistedRefreshToken;
            internal bool Accepted;
            internal SemaphoreSlim Gate;
            internal TokenResolver Resolver;

            internal OAuthAuthorization(Account account, OAuth2Data data)
            {
                Email = account.Email;
                AccountId = account.Id;
                MailService = data.AuthAssistantId;
                _initialRefreshToken = data.RefreshToken;
                RefreshToken = data.RefreshToken;
                PersistedRefreshToken = data.RefreshToken;
            }

            internal bool MatchesCurrent(OAuth2Data data)
            {
                return string.Equals(MailService, data.AuthAssistantId, StringComparison.Ordinal) &&
                    string.Equals(RefreshToken, data.RefreshToken, StringComparison.Ordinal);
            }

            internal bool Matches(OAuth2Data data)
            {
                return string.Equals(MailService, data.AuthAssistantId, StringComparison.Ordinal) &&
                    (string.Equals(RefreshToken, data.RefreshToken, StringComparison.Ordinal) ||
                     string.Equals(_initialRefreshToken, data.RefreshToken, StringComparison.Ordinal));
            }

            internal bool Matches(OAuthAuthorization other)
            {
                return string.Equals(MailService, other.MailService, StringComparison.Ordinal) &&
                    (string.Equals(RefreshToken, other.RefreshToken, StringComparison.Ordinal) ||
                     string.Equals(_initialRefreshToken, other.RefreshToken, StringComparison.Ordinal));
            }
        }

        internal class BasicCredentialsProvider : ICredentialsProvider
        {
            public BasicCredentials BasicCredentials { get; set; }

            public Task<AccountCredentials> GetCredentialsAsync(HashSet<string> supportedAuthMechanisms, CancellationToken cancellationToken = default)
            {
                return Task.FromResult<AccountCredentials>(BasicCredentials);
            }
        }

        private sealed class OAuth2CredentialsProvider : ICredentialsProvider
        {
            private readonly CredentialsManager _manager;
            private readonly Account _account;
            private readonly OAuthAuthorization _authorization;

            internal OAuth2CredentialsProvider(CredentialsManager manager, Account account, OAuthAuthorization authorization)
            {
                _manager = manager;
                _account = account;
                _authorization = authorization;
            }

            public async Task<AccountCredentials> GetCredentialsAsync(HashSet<string> supportedAuthMechanisms, CancellationToken cancellationToken = default)
            {
                return new OAuth2Credentials()
                {
                    UserName = _authorization.Email.Address,
                    AccessToken = await _manager.GetAccessTokenAsync(_account, _authorization, cancellationToken).ConfigureAwait(false)
                };
            }
        }

        internal class ProtonCredentialsProvider : ICredentialsProvider
        {
            public ProtonCredentials Credentials { get; set; }

            public Task<AccountCredentials> GetCredentialsAsync(HashSet<string> supportedAuthMechanisms, CancellationToken cancellationToken = default)
            {
                return Task.FromResult((AccountCredentials)Credentials);
            }
        }

        private void CheckDisposedLocked()
        {
            if (disposedValue)
            {
                throw new ObjectDisposedException(nameof(CredentialsManager));
            }
        }

        protected virtual void Dispose(bool disposing)
        {
            lock (_authorizationLock)
            {
                if (disposedValue)
                {
                    return;
                }
                disposedValue = true;
                if (disposing)
                {
                    foreach (var resolver in _resolvers)
                    {
                        resolver.Dispose();
                    }
                    _resolvers.Clear();
                    _acceptedAuthorizations.Clear();
                    _validatedAuthorizations.Clear();
                    _knownAuthorizations.Clear();
                    foreach (var gate in _authorizationGates)
                    {
                        gate.Dispose();
                    }
                    _authorizationGates.Clear();
                }
            }
        }

        // // TODO: override finalizer only if 'Dispose(bool disposing)' has code to free unmanaged resources
        // ~CredentialsManager()
        // {
        //     // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
        //     Dispose(disposing: false);
        // }

        public void Dispose()
        {
            // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }
    }
}
