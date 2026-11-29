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
using Tuvi.Core.DataStorage;
using Tuvi.Core.Entities;
using Tuvi.Core.Utils;

namespace Tuvi.Core
{
    /// <summary>
    /// Provides mail operations and owns the resources used by the core.
    /// </summary>
    /// <remarks>
    /// Dispose waits for scheduled checks and cleanup; repeated calls share the result.
    /// Accepted deletions finish before credentials and storage close. Dispose also waits for
    /// an accepted reset, whose errors remain on the reset task.
    /// Dispose this core before creating another owner of the same database, even after failed reset.
    /// Active checks, service operations, their handlers and synchronous cancellation callbacks must forward
    /// initialization, deletion, reset and disposal requests to the owner and return.
    /// Direct calls throw InvalidOperationException, including during shutdown. An active deletion
    /// cannot wait for its own shutdown.
    /// New profile-service requests throw ObjectDisposedException after shutdown; issued references are not revoked.
    /// </remarks>
    public interface ITuviMail : IDisposable
    {
        ISecurityManager GetSecurityManager();
        IBackupManager GetBackupManager();
        ICredentialsManager CredentialsManager { get; }
        ITextUtils GetTextUtils();
        IAIAgentsStorage GetAIAgentsStorage();

        event EventHandler<MessagesReceivedEventArgs> MessagesReceived;
        event EventHandler<UnreadMessagesReceivedEventArgs> UnreadMessagesReceived;
        event EventHandler<MessageDeletedEventArgs> MessageDeleted;
        event EventHandler<MessagesAttributeChangedEventArgs> MessagesIsReadChanged;
        event EventHandler<MessagesAttributeChangedEventArgs> MessagesIsFlaggedChanged;
        event EventHandler<AccountEventArgs> AccountAdded;
        event EventHandler<AccountEventArgs> AccountUpdated;
        event EventHandler<AccountEventArgs> AccountDeleted;
        event EventHandler<FolderCreatedEventArgs> FolderCreated;
        event EventHandler<FolderDeletedEventArgs> FolderDeleted;
        event EventHandler<FolderRenamedEventArgs> FolderRenamed;
        event EventHandler<ExceptionEventArgs> ExceptionOccurred;
        event EventHandler<ContactAddedEventArgs> ContactAdded;
        event EventHandler<ContactChangedEventArgs> ContactChanged;
        event EventHandler<ContactDeletedEventArgs> ContactDeleted;

        Task TestMailServerAsync(string serverAddress, int serverPort, MailProtocol protocol, ICredentialsProvider credentialsProvider, CancellationToken cancellationToken = default);

        /// <summary>Validate the password and initialize mail synchronization.</summary>
        /// <returns>True if password was accepted.</returns>
        /// <remarks>
        /// Registers checks from saved accounts; each check obtains its mailbox when it runs.
        /// Mailbox failures are reported through ExceptionOccurred and can be retried by later checks.
        /// A closed core rejects initialization; stop failures propagate and outdated account lists are reloaded.
        /// </remarks>
        /// <exception cref="InvalidOperationException">Called from this core's active check, service operation, message handler or cancellation callback.</exception>
        Task<bool> InitializeApplicationAsync(string password, CancellationToken cancellationToken = default);

        /// <summary>Check whether the application has never been initialized.</summary>
        Task<bool> IsFirstApplicationStartAsync(CancellationToken cancellationToken = default);

        /// <summary>Erase application data and permanently close this core.</summary>
        /// <remarks>
        /// The first accepted call blocks new profile work, stops owned checks and resets data once.
        /// Concurrent and later calls share its final result, including failure, without retry.
        /// Errors stopping checks or closing mailboxes prevent reset; earlier replacement errors remain in the log.
        /// Dispose this core before recreating core,
        /// storage and security manager instances. If disposal starts first, reset is rejected
        /// and the file is preserved. New contact notifications stop; admitted callbacks are not awaited.
        /// </remarks>
        /// <exception cref="DataBaseException" />
        /// <exception cref="InvalidOperationException">Called from this core's check or cancellation callback.</exception>
        /// <exception cref="ObjectDisposedException">Ordinary disposal was accepted before reset.</exception>
        Task ResetApplicationAsync();

        /// <summary>
        /// Change application password.
        /// </summary>
        Task<bool> ChangeApplicationPasswordAsync(string currentPassword, string newPassword, CancellationToken cancellationToken = default);

        Task<bool> ExistsAccountWithEmailAddressAsync(EmailAddress email, CancellationToken cancellationToken = default);
        Task<Account> GetAccountAsync(EmailAddress email, CancellationToken cancellationToken = default);
        Task<List<Account>> GetAccountsAsync(CancellationToken cancellationToken = default);
        Task<IReadOnlyList<CompositeAccount>> GetCompositeAccountsAsync(CancellationToken cancellationToken = default);
        Task<IAccountService> GetAccountServiceAsync(EmailAddress email, CancellationToken cancellationToken = default);
        /// <summary>Add an account and register its synchronization.</summary>
        /// <remarks>
        /// Cancellation applies through the storage write. Before AccountAdded, keys and authorization are ready,
        /// the temporary mailbox is closed and synchronization is registered, regardless of late cancellation.
        /// Checks or service commands create the working mailbox.
        /// Setup and notification failures still propagate.
        /// </remarks>
        /// <exception cref="InvalidOperationException">Another addition, restoration or deletion owns this address.</exception>
        Task AddAccountAsync(Account account, CancellationToken cancellationToken = default);
        /// <summary>Stop synchronization and delete the account and its folders.</summary>
        /// <remarks>
        /// Cancellation is observed before stopping synchronization; accepted deletion runs without caller cancellation.
        /// The first accepted deletion owns the saved record until completion. A concurrent call,
        /// including notification reentry, is rejected. Conflicting additions/restorations are rejected.
        /// Service calls finish before the account and its ordinary and decentralized history are deleted atomically.
        /// A transaction failure preserves keys and attempts recovery of previously requested synchronization;
        /// the original error propagates even if recovery fails. Recovered checks create their mailbox when they run.
        /// After commit, cache/key cleanup and
        /// AccountDeleted still run if a contact notification fails. External shutdown waits for
        /// accepted deletion and recovery; its callbacks must request shutdown through the owner and return.
        /// </remarks>
        /// <exception cref="InvalidOperationException">Called from this core's check, service operation or cancellation callback, or the address is being added, restored or deleted.</exception>
        /// <exception cref="AccountIsNotExistInDatabaseException">The expected account record has been removed or replaced.</exception>
        Task DeleteAccountAsync(Account account, CancellationToken cancellationToken = default);
        /// <summary>Update account settings and synchronization before notifying AccountUpdated.</summary>
        /// <remarks>
        /// Preparation and the storage write observe cancellation. After success, service/cache,
        /// scheduler setup and AccountUpdated finish without caller cancellation; failures still propagate.
        /// PreserveCurrent retains saved OAuth authorization and rejects an entire Basic request for an OAuth account.
        /// AcceptNewLogin requires a positive saved ID and complete OAuth data; the latest token and settings commit together.
        /// Incoming source changes block admission and wait for previous checks and service calls.
        /// Other calls wait and reload saved state.
        /// Failure before the write preserves the scheduler registration. The next check or service request
        /// uses the saved settings.
        /// Active checks, service operations and callbacks must forward source-change requests to the owner and return.
        /// </remarks>
        /// <exception cref="ArgumentException">AcceptNewLogin has no positive saved ID or complete OAuth data,
        /// or account contains Basic credentials while the saved account uses OAuth with PreserveCurrent.</exception>
        /// <exception cref="InvalidOperationException">Deletion owns this address, or the caller would wait for its own account operation or source transition.</exception>
        Task UpdateAccountAsync(Account account, OAuthUpdateMode oauthMode, CancellationToken cancellationToken = default);
        Task CreateHybridAccountAsync(Account account, CancellationToken cancellationToken = default);

        Task CheckForNewMessagesInFolderAsync(CompositeFolder folder, CancellationToken cancellationToken = default);
        Task CheckForNewInboxMessagesAsync(CancellationToken cancellationToken = default);

        Task<IEnumerable<Contact>> GetContactsAsync(CancellationToken cancellationToken = default);

        Task<IReadOnlyList<Contact>> GetContactsAsync(int count, Contact lastContact, ContactsSortOrder sortOrder, CancellationToken cancellationToken = default);

        Task SetContactNameAsync(EmailAddress contactEmail, string newName, CancellationToken cancellationToken = default);

        Task SetContactAvatarAsync(EmailAddress contactEmail, byte[] avatarBytes, int avatarWidth, int avatarHeight, CancellationToken cancellationToken = default);

        Task RemoveContactAsync(EmailAddress contactEmail, CancellationToken cancellationToken = default);

        Task<IReadOnlyList<Message>> GetAllEarlierMessagesAsync(int count, Message lastMessage, CancellationToken cancellationToken = default);

        Task<IReadOnlyList<Message>> GetContactEarlierMessagesAsync(EmailAddress contactEmail, int count, Message lastMessage, CancellationToken cancellationToken = default);

        Task<IReadOnlyList<Message>> GetFolderEarlierMessagesAsync(Folder folder, int count, Message lastMessage, CancellationToken cancellationToken = default);
        Task<IReadOnlyList<Message>> GetFolderEarlierMessagesAsync(CompositeFolder folder, int count, Message lastMessage, CancellationToken cancellationToken = default);

        Task<int> GetUnreadCountForAllAccountsInboxAsync(CancellationToken cancellationToken = default);

        /// <summary>Get unread stored-message counts by contact email.</summary>
        Task<IReadOnlyDictionary<EmailAddress, int>> GetUnreadMessagesCountByContactAsync(CancellationToken cancellationToken = default);

        Task DeleteMessagesAsync(IReadOnlyList<Message> messages, CancellationToken cancellationToken = default);

        Task RestoreFromBackupIfNeededAsync(Uri downloadUri);

        Task MarkMessagesAsReadAsync(IEnumerable<Message> messages, CancellationToken cancellationToken = default);
        Task MarkMessagesAsUnReadAsync(IEnumerable<Message> messages, CancellationToken cancellationToken = default);
        Task FlagMessagesAsync(IEnumerable<Message> messages, CancellationToken cancellationToken = default);
        Task UnflagMessagesAsync(IEnumerable<Message> messages, CancellationToken cancellationToken = default);
        Task<Message> GetMessageBodyAsync(Message message, CancellationToken cancellationToken = default);
        Task<Message> GetMessageBodyHighPriorityAsync(Message message, CancellationToken cancellationToken = default);

        /// <summary>
        /// Send message in ordinary way without any additional protection.
        /// </summary>
        Task SendMessageAsync(Message message, bool encrypt, bool sign, CancellationToken cancellationToken = default);

        Task<Message> CreateDraftMessageAsync(Account account, Message message, CancellationToken cancellationToken = default);
        Task<Message> UpdateDraftMessageAsync(uint id, Message message, CancellationToken cancellationToken = default);

        Task MoveMessagesAsync(IReadOnlyList<Message> messages, CompositeFolder targetFolder, CancellationToken cancellationToken = default);
        Task UpdateMessageProcessingResultAsync(Message message, string result, CancellationToken cancellationToken = default);

        /// <summary>
        /// Create a new folder in the specified mailbox
        /// </summary>
        /// <param name="accountEmail">Email address of the account</param>
        /// <param name="folderName">Name of the folder to create</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>Created folder</returns>
        Task<Folder> CreateFolderAsync(EmailAddress accountEmail, string folderName, CancellationToken cancellationToken = default);

        /// <summary>
        /// Delete a folder from an account's mailbox
        /// </summary>
        /// <param name="accountEmail">Email address of the account</param>
        /// <param name="folder">Folder to delete</param>
        /// <param name="cancellationToken">Cancellation token</param>
        Task DeleteFolderAsync(EmailAddress accountEmail, Folder folder, CancellationToken cancellationToken = default);

        /// <summary>
        /// Rename a folder in an account's mailbox
        /// </summary>
        /// <param name="accountEmail">Email address of the account</param>
        /// <param name="folder">Folder to rename</param>
        /// <param name="newName">New name for the folder</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>Renamed folder</returns>
        Task<Folder> RenameFolderAsync(EmailAddress accountEmail, Folder folder, string newName, CancellationToken cancellationToken = default);

        Task<string> ClaimDecentralizedNameAsync(string name, Account account, CancellationToken cancellationToken = default);
    }
}
