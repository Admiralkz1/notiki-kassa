using System.Collections.Generic;
using Notikikassa.Core.Domain;

namespace Notikikassa.Core.Abstractions
{
    /// <summary>Активные назначения и локальный статус расходуются атомарно вместе с чеком.</summary>
    public interface ISerializedAssignmentStore
    {
        IList<SerializedAssignment> ListActive();
        SerializedAssignment GetActive(string assignmentUid);
        void ApplyServerAssignments(IList<SerializedAssignment> assignments);
    }
}

namespace Notikikassa.Core.Sync
{
    using Notikikassa.Core.Domain;

    /// <summary>Дополнительный API для назначения серийных экземпляров; необязателен для старых тестовых транспортов.</summary>
    public interface ISerializedAssignmentTransport
    {
        IList<SerializedAssignment> GetSerializedAssignments(SyncCredentials credentials);
    }

    /// <summary>Секреты назначений — отдельный DPAPI-файл, не резервируется вместе с SQLite.</summary>
    public interface ISerializedAssignmentSecretStore
    {
        IDictionary<string, string> Load();
        void Save(IDictionary<string, string> capabilities);
    }
}
