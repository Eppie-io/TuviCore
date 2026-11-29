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
using TuviPgpLib;

namespace Tuvi.Core.DataStorage
{
    public interface IDataStorage : IDecDeliveryStorage, IPasswordProtectedStorage, IKeyStorage, IDecStorage, IAIAgentsStorage, IDisposable
    {
        event EventHandler<ContactAddedEventArgs> ContactAdded;
        event EventHandler<ContactChangedEventArgs> ContactChanged;
        event EventHandler<ContactDeletedEventArgs> ContactDeleted;
        /// <summary>
        /// Add account to storage.
        /// </summary>
        /// <exception cref="DataBaseException"/>
        /// <exception cref="AccountAlreadyExistInDatabaseException"/>
        Task AddAccountAsync(Account accountData, CancellationToken cancellationToken = default);

        /// <summary>
        /// Delete the account and all of its ordinary and decentralized history in one transaction.
        /// </summary>
        /// <exception cref="DataBaseException"/>
        /// <exception cref="NoCollectionException"/>
        /// <exception cref="AccountDeletionCommittedException">Deletion committed but a contact notification failed.</exception>
        Task DeleteAccountAsync(Account accountData, CancellationToken cancellationToken = default);

        /// <summary>
        /// Delete the account with <paramref name="accountEmail"/> and all of its history in one transaction.
        /// </summary>
        /// <exception cref="DataBaseException"/>
        /// <exception cref="NoCollectionException"/>
        /// <exception cref="AccountDeletionCommittedException">Deletion committed but a contact notification failed.</exception>
        Task DeleteAccountByEmailAsync(EmailAddress accountEmail, CancellationToken cancellationToken = default);

        /// <summary>
        /// Update account and authorization data, validating a nonzero account ID before writing.
        /// </summary>
        /// <exception cref="DataBaseException"/>
        /// <exception cref="AccountIsNotExistInDatabaseException"/>
        Task UpdateAccountAuthAsync(Account accountData, CancellationToken cancellationToken = default);

        /// <summary>
        /// Update account fields without changing authorization, validating a supplied nonzero account ID.
        /// </summary>
        /// <exception cref="DataBaseException"/>
        Task UpdateAccountAsync(Account accountData, CancellationToken cancellationToken = default);

        /// <summary>
        /// Save a rotated OAuth refresh token only while its account, assistant and previous token still match.
        /// An already persisted result also succeeds; a superseded authorization returns false.
        /// </summary>
        Task<bool> TryUpdateOAuthRefreshTokenAsync(int accountId, string authAssistantId, string expectedRefreshToken,
            string refreshToken, CancellationToken cancellationToken = default);

        /// <summary>
        /// Update account folder structure in storage if it exist.
        /// </summary>
        /// <exception cref="DataBaseException"/>
        Task UpdateAccountFolderStructureAsync(Account accountData, CancellationToken cancellationToken = default);

        /// <summary>
        /// Get account by email address from storage.
        /// </summary>
        /// <returns>Account</returns>
        /// <exception cref="DataBaseException"/>
        /// <exception cref="AccountIsNotExistInDatabaseException"/>
        Task<Account> GetAccountAsync(EmailAddress accountEmail, CancellationToken cancellationToken = default);

        /// <summary>
        /// Get all accounts from storage.
        /// </summary>
        /// <returns>Accounts list</returns>
        Task<List<Account>> GetAccountsAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Check if account with <paramref name="email"/> exist in storage.
        /// </summary>
        /// <exception cref="DataBaseException"/>
        Task<bool> ExistsAccountWithEmailAddressAsync(EmailAddress accountEmail, CancellationToken cancellationToken = default);

        /// <summary>
        /// Add new account group with unique name to the storage
        /// </summary>
        /// <param name="group"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        Task AddAccountGroupAsync(AccountGroup group, CancellationToken cancellationToken = default);

        /// <summary>
        /// Retuens the list of all account groups 
        /// </summary>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        Task<IReadOnlyList<AccountGroup>> GetAccountGroupsAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Deletes given group from the storage
        /// </summary>
        /// <param name="group"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        Task DeleteAccountGroupAsync(AccountGroup group, CancellationToken cancellationToken = default);

        /// <summary>
        /// Add message to storage. Throws exception if message already exists in storage.
        /// </summary>
        /// <exception cref="DataBaseException"/>
        /// <exception cref="MessageAlreadyExistInDatabaseException"/>
        Task AddMessageAsync(EmailAddress accountEmail, Message message, bool updateUnreadAndTotal = true, CancellationToken cancellationToken = default);

        /// <summary>
        /// Update <paramref name="message"/> in storage.
        /// </summary>
        /// <exception cref="DataBaseException"/>
        /// <exception cref="NoCollectionException"/>
        Task UpdateMessageAsync(EmailAddress accountEmail, Message message, bool updateUnreadAndTotal = true, CancellationToken cancellationToken = default);

        /// <summary>
        /// Update <paramref name="messages"/> in storage.
        /// </summary>
        /// <exception cref="DataBaseException"/>
        /// <exception cref="NoCollectionException"/>
        Task UpdateMessagesAsync(EmailAddress accountEmail, IEnumerable<Message> messages, bool updateUnreadAndTotal = true, CancellationToken cancellationToken = default);

        Task UpdateMessagesFlagsAsync(EmailAddress accountEmail, IEnumerable<Message> messages, bool updateUnreadAndTotal = true, CancellationToken cancellationToken = default);

        /// <summary>
        /// Add list of messages to storage. Messages existed in storage are updated.
        /// </summary>
        /// <exception cref="DataBaseException"/>
        Task AddMessageListAsync(EmailAddress accountEmail, string folder, IReadOnlyList<Message> messages, bool updateUnreadAndTotal = true, CancellationToken cancellationToken = default);

        /// <summary>
        /// Get message by <paramref name="id"/> from storage.
        /// </summary>
        /// <returns>Null if message with <paramref name="id"/> doesn't exist.</returns>
        /// <exception cref="DataBaseException"/>
        /// <exception cref="NoCollectionException"/>
        Task<Message> GetMessageAsync(EmailAddress accountEmail, string folder, uint id, bool fast = false, CancellationToken cancellationToken = default);

        /// <summary>
        /// Get messages from storage. If <paramref name="count"/> is 0 - get all existing messages
        /// </summary>
        /// <param name="count">Maximum amount of messages returned ordered by Message.Id descending. If 0 - get all existing messages</param>
        /// <returns>Messages list</returns>
        /// <exception cref="DataBaseException"/>
        /// <exception cref="NoCollectionException"/>
        Task<IReadOnlyList<Message>> GetMessageListAsync(EmailAddress accountEmail, string folder, uint count, CancellationToken cancellationToken = default);

        /// <summary>
        /// Get messages  from storage.
        /// </summary>
        /// <param name="fromUid">Only messages starting with Id</param>
        /// <param name="count">Maximum amount of messages returned.</param>
        /// <returns>Messages list ordered by Id descending.<returns>
        /// <exception cref="DataBaseException"/>
        /// <exception cref="NoCollectionException"/>
        Task<IReadOnlyList<Message>> GetMessageListAsync(EmailAddress accountEmail, string folder, uint fromUid, uint count, bool fast = false, CancellationToken cancellationToken = default);

        /// <summary>
        /// Get messages from storage by range.
        /// </summary>
        /// <param name="range">Only messages with Id from the given range</param>
        /// <returns>Messages list ordered by Id descending.<returns>
        /// <exception cref="DataBaseException"/>
        /// <exception cref="NoCollectionException"/>
        Task<IReadOnlyList<Message>> GetMessageListAsync(EmailAddress accountEmail, string folder, (uint, uint) range, bool fast = false, CancellationToken cancellationToken = default);

        /// <summary>
        /// Get amount of messages stored.
        /// </summary>
        /// <exception cref="DataBaseException"/>
        /// <exception cref="NoCollectionException"/>
        Task<uint> GetMessagesCountAsync(EmailAddress accountEmail, string folder, CancellationToken cancellationToken = default);

        /// <summary>
        /// Get the latest stored message.
        /// </summary>
        /// <param name="email"></param>
        /// <param name="folder"></param>
        /// <param name="cancellationToken"></param>
        /// <exception cref="DataBaseException"/>
        /// <exception cref="NoCollectionException"/>
        Task<Message> GetLatestMessageAsync(EmailAddress accountEmail, string folder, CancellationToken cancellationToken = default);

        /// <summary>
        /// Gets the earliest stored message in the folder
        /// </summary>
        /// <param name="accountEmail"></param>
        /// <param name="folder"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        Task<Message> GetEarliestMessageAsync(EmailAddress accountEmail, string folder, CancellationToken cancellationToken = default);
        Task<Message> GetEarliestMessageAsync(Folder folder, CancellationToken cancellationToken = default);

        /// <summary>
        /// Gets the list of stored messages earlier that last message
        /// </summary>
        /// <param name="folder"></param>
        /// <param name="count"></param>
        /// <param name="lastMessage"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        Task<IReadOnlyList<Message>> GetEarlierMessagesAsync(Folder folder, int count, Message lastMessage, CancellationToken cancellationToken);


        /// <summary>
        /// Gets the list of stored messages earlier that last message from given <paramref name="folders"/>
        /// </summary>
        /// <param name="folders"></param>
        /// <param name="count"></param>
        /// <param name="lastMessage"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        Task<IReadOnlyList<Message>> GetEarlierMessagesInFoldersAsync(IEnumerable<Folder> folders, int count, Message lastMessage, CancellationToken cancellationToken);


        /// <summary>
        /// Check if message with <paramref name="uid"/> exists in storage.
        /// </summary>
        /// <exception cref="DataBaseException"/>
        Task<bool> IsMessageExistAsync(EmailAddress accountEmail, string folder, uint uid, CancellationToken cancellationToken = default);

        /// <summary>
        /// Delete mailbox folder with all its content.
        /// </summary>
        /// <exception cref="DataBaseException"/>
        Task DeleteFolderAsync(EmailAddress accountEmail, string folder, CancellationToken cancellationToken = default);

        /// <summary>Delete folder messages only if the account still has the expected ID.</summary>
        /// <exception cref="AccountIsNotExistInDatabaseException"/>
        Task DeleteFolderAsync(Account account, string folder, CancellationToken cancellationToken = default);

        /// <summary>
        /// Update folder path for messages when a folder is renamed.
        /// </summary>
        /// <exception cref="DataBaseException"/>
        Task UpdateFolderPathAsync(EmailAddress accountEmail, string oldFolderName, string newFolderName, CancellationToken cancellationToken = default);

        /// <summary>
        /// Delete message with <paramref name="uid"/> from storage.
        /// </summary>
        /// <exception cref="DataBaseException"/>
        /// <exception cref="NoCollectionException"/>
        Task DeleteMessageAsync(EmailAddress accountEmail, string folder, uint uid, bool updateUnreadAndTotal = true, CancellationToken cancellationToken = default);

        /// <summary>
        /// Delete messages list from storage.
        /// </summary>
        /// <exception cref="DataBaseException"/>
        /// <exception cref="NoCollectionException"/>
        Task DeleteMessagesAsync(EmailAddress accountEmail, string folder, IEnumerable<uint> messages, bool updateUnreadAndTotal = true, CancellationToken cancellationToken = default);

        /// <summary>
        /// Get list of stored messages earlier than lastMessage containing contactEmail as sender or recipient
        /// </summary>
        /// <exception cref="DataBaseException"/>
        Task<IReadOnlyList<Message>> GetEarlierContactMessagesAsync(EmailAddress contactEmail, int count, Message lastMessage, CancellationToken cancellationToken);

        /// <summary>
        /// Get number of unread stored messages
        /// </summary>
        /// <exception cref="DataBaseException"/>
        Task<int> GetUnreadMessagesCountAsync(EmailAddress accountEmail, string folder, CancellationToken cancellationToken = default);

        /// <summary>
        /// Get list of contacts in address book
        /// </summary>
        /// <exception cref="DataBaseException"/>
        Task<IEnumerable<Contact>> GetContactsAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Get paged list of contacts in address book.
        /// </summary>
        /// <param name="count">Maximum number of contacts to return</param>
        /// <param name="lastContact">
        /// The last contact from the previous page, or <c>null</c> for the first page.
        /// When not <c>null</c>, this must be the fully populated <see cref="Contact"/> instance
        /// as returned by this API (including properties such as <see cref="Contact.Email"/> and
        /// <see cref="Contact.LastMessageData"/>) so that sorting and paging can be computed correctly.
        /// </param>
        /// <param name="sortOrder">The sort order for contacts</param>
        /// <param name="cancellationToken"></param>
        /// <returns>List of contacts</returns>
        /// <exception cref="DataBaseException"/>
        Task<IReadOnlyList<Contact>> GetContactsAsync(int count, Contact lastContact, ContactsSortOrder sortOrder, CancellationToken cancellationToken);

        /// <summary>
        /// Gets contact with <paramref name="contactEmail"/>
        /// </summary>
        /// <returns>Contact with <paramref name="contactEmail"/> if exists, otherwise null</returns>
        /// <exception cref="DataBaseException"/>
        Task<Contact> GetContactAsync(EmailAddress contactEmail, CancellationToken cancellationToken);

        /// <summary>
        /// Add contact to address book if contact doesn't exist there. 
        /// </summary>
        /// <exception cref="DataBaseException"/>
        Task AddContactAsync(Contact contact, CancellationToken cancellationToken);

        /// <summary>
        /// Try to add contact to address book
        /// </summary>
        /// <param name="contact">Contact to add</param>
        /// <param name="cancellationToken"></param>
        /// <returns>True if <paramref name="contact"/> was successfully added and False if <paramref name="contact"/> already exists or exception occured</returns>
        /// <exception cref="DataBaseResetException">Storage access has permanently ended because of reset.</exception>
        Task<bool> TryAddContactAsync(Contact contact, CancellationToken cancellationToken);

        /// <summary>
        /// Check if contact with <paramref name="email"/> exist in storage.
        /// </summary>
        /// <exception cref="DataBaseException"/>
        Task<bool> ExistsContactWithEmailAddressAsync(EmailAddress accountEmail, CancellationToken cancellationToken);

        /// <summary>
        /// Sets contact's avatar
        /// </summary>
        /// <param name="contactEmail">The email of contact whose avatar will be set</param>
        /// <param name="avatarBytes">Array of bytes with image data</param>
        /// <param name="avatarWidth">Avatar width in pixels</param>
        /// <param name="avatarHeight">Avatar height in pixels</param>
        /// <param name="cancellationToken"></param>
        /// <exception cref="DataBaseException"/>
        Task SetContactAvatarAsync(EmailAddress contactEmail, byte[] avatarBytes, int avatarWidth, int avatarHeight, CancellationToken cancellationToken);

        /// <summary>
        /// Updates contact
        /// </summary>
        /// <exception cref="DataBaseException"/>
        Task UpdateContactAsync(Contact contact, CancellationToken cancellationToken);

        /// <summary>
        /// Removes contact from address book
        /// </summary>
        /// <param name="contactEmail">Email of the contact to remove</param>
        /// <param name="cancellationToken"></param>
        /// <exception cref="DataBaseException"/>
        Task RemoveContactAsync(EmailAddress contactEmail, CancellationToken cancellationToken);

        /// <summary>
        /// Removes avatar info from the contact and file with avatar from FileStorage
        /// </summary>
        /// <param name="contactEmail">Email of the contact whose avatar need to remove</param>
        /// <param name="cancellationToken"></param>
        /// <exception cref="DataBaseException"/>
        Task RemoveContactAvatarAsync(EmailAddress contactEmail, CancellationToken cancellationToken);

        /// <summary>
        /// Tries to find the last message that refers to contact <paramref name="contactEmail"/> in folder <paramref name="folder"/> of the account with email <paramref name="email"/>. If no message is found, returns null
        /// </summary>
        /// <param name="email"></param>
        /// <param name="folder"></param>
        /// <param name="contactEmail"></param>
        /// <param name="cancellationToken"></param>
        /// <exception cref="DataBaseException"/>
        Task<Message> GetContactLastMessageAsync(EmailAddress accountEmail, string folder, EmailAddress contactEmail, CancellationToken cancellationToken);

        /// <summary>
        /// Get number of unread stored messages for contact with <paramref name="contactEmail"/> in the <paramref name="accountEmail"/>.
        /// </summary>
        /// <param name="contactEmail"></param>
        /// <exception cref="DataBaseException"/>
        Task<int> GetContactUnreadMessagesCountAsync(EmailAddress contactEmail, CancellationToken cancellationToken);

        /// <summary>
        /// Get number of unread stored messages for each email the dictionary of <paramref name="contacts"/> in the <paramref name="accountEmail"/>.
        /// </summary>
        /// <param name="accountEmail"></param>
        /// <param name="contacts"></param>
        /// <exception cref="DataBaseException"/>
        Task<IReadOnlyDictionary<EmailAddress, int>> GetUnreadMessagesCountByContactAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Get all the settings.
        /// </summary>
        Task<Settings> GetSettingsAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Save all the settings.
        /// </summary>
        Task SetSettingsAsync(Settings settings, CancellationToken cancellationToken = default);

        /// <summary>
        /// Update account email to a new one.
        /// </summary>
        Task UpdateAccountEmailAsync(EmailAddress prev, EmailAddress email, CancellationToken cancellationToken = default);

        /// <summary>
        /// Sets the processing result for a given message.
        /// </summary>
        /// <param name="message">The message for which the result is being set.</param>
        /// <param name="result">The result of the processing.</param>
        Task UpdateMessageProcessingResultAsync(Message message, string result, CancellationToken cancellationToken = default);
    }
}
