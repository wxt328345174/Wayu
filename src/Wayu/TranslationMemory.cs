namespace Wayu;

// Owned by one main window. Only completed results can outlive a session.
internal sealed class TranslationMemory
{
    internal sealed record Entry(string Text, long Request, int Session, Source Source);

    // The translator locks the lane around lookup, pending-request registration
    // and completion. A hit changes recency and needs the same lock as a write.
    internal sealed class Lru(StringComparer comparer)
    {
        const int Capacity = 200;
        Dictionary<string, LinkedListNode<(string Body, Entry Result)>> index = new(comparer);
        LinkedList<(string Body, Entry Result)> order = new();
        internal int Count => index.Count;

        void Touch(LinkedListNode<(string Body, Entry Result)> node)
        {
            if (node == order.Last) return;
            order.Remove(node);
            order.AddLast(node);
        }

        internal Entry? Get(string body)
        {
            if (!index.TryGetValue(body, out var node)) return null;
            Touch(node);
            return node.Value.Result;
        }

        internal bool Put(string body, Entry entry)
        {
            if (index.TryGetValue(body, out var node))
            {
                node.Value = (node.Value.Body, entry);
                Touch(node);
                return false;
            }
            if (Count == Capacity)
            {
                // Recycle the oldest node instead of allocating one per miss.
                node = order.First!;
                index.Remove(node.Value.Body);
                node.Value = (body, entry);
                Touch(node);
                index.Add(body, node);
                return true;
            }
            index.Add(body, order.AddLast((body, entry)));
            return false;
        }

        // The new lane is still private. Move both collections together, leaving
        // any late callback from the previous session its own empty collections.
        internal void TakeFrom(Lru previous)
        {
            lock (previous)
            {
                (index, previous.index) = (previous.index, index);
                (order, previous.order) = (previous.order, order);
            }
        }
    }

    internal sealed class Store
    {
        internal Lru Incoming { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal Lru Outgoing { get; } = new(StringComparer.Ordinal);
    }

    // Profile includes the model and the credential slot ID. Never retain the
    // client, the credential value, or any session callbacks in this object.
    readonly record struct Scope(ModelProfile Profile, string Endpoint, bool Japan, string Language);
    (Scope Scope, Store Store)? active;

    internal void Clear() => active = null;

    internal void CheckModel(ModelProfile profile)
    {
        if (active is { } last && last.Scope.Profile != profile) Clear();
    }

    // Called on the UI thread before the new session starts its workers.
    internal void Attach(Store store, ModelClient translation, TranslationPlan plan)
    {
        if (translation.TranslationEndpoint is not { } endpoint)
        {
            Clear();
            return;
        }
        var scope = new Scope(endpoint.Profile, endpoint.Scope, plan.Japan, plan.Resources.ContentId);
        if (active is { } last && last.Scope == scope)
        {
            store.Incoming.TakeFrom(last.Store.Incoming);
            store.Outgoing.TakeFrom(last.Store.Outgoing);
        }
        active = (scope, store);
    }
}

public sealed partial class Translator
{
    internal TranslationMemory.Store Memory { get; } = new();
    internal void UseMemory(TranslationMemory memory, ModelScheduler? scheduler = null)
    {
        if (scheduler != null) jobs.Attach(scheduler);
        memory.Attach(Memory, services.Translation, Plan);
        inPeak = Memory.Incoming.Count;
        outPeak = Memory.Outgoing.Count;
    }
}
