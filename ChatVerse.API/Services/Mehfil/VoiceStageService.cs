using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;

namespace ChatVerse.API.Services.Mehfil;

// ============================================================
//  Voice Room stage — many people can talk at once, the host decides who.
//
//   • Host is always on stage (not counted against the cap).
//   • Up to SpeakerCap other people may hold an open mic at the same time
//     (default 6, host can set 1–40). Everyone else listens and may raise
//     a hand; the host approves while a slot is free.
//   • The cap is enforced in ONE conditional Mongo update, so two
//     approvals racing each other can't push the stage over the cap.
//   • Who may publish audio is mirrored onto LiveKit participant
//     permissions (no reconnect needed) by the hub.
// ============================================================

public sealed class VoiceStageSpeaker
{
    [BsonElement("userId")] public string UserId { get; set; } = default!;
    [BsonElement("username")] public string Username { get; set; } = default!;
    [BsonElement("since")] public DateTime Since { get; set; }
}

public sealed class VoiceStageHand
{
    [BsonElement("userId")] public string UserId { get; set; } = default!;
    [BsonElement("username")] public string Username { get; set; } = default!;
    [BsonElement("raisedAt")] public DateTime RaisedAt { get; set; }
}

public sealed class VoiceStage
{
    /// <summary>The Mehfil room id.</summary>
    [BsonId] public string RoomId { get; set; } = default!;
    [BsonElement("speakerCap")] public int SpeakerCap { get; set; } = VoiceStageService.DefaultCap;
    [BsonElement("speakers")] public List<VoiceStageSpeaker> Speakers { get; set; } = new();
    [BsonElement("hands")] public List<VoiceStageHand> Hands { get; set; } = new();
    [BsonElement("updatedAt")] public DateTime UpdatedAt { get; set; }
}

public sealed class VoiceStageService
{
    public const int DefaultCap = 6;
    public const int MaxCap = 40;

    private readonly IMongoCollection<VoiceStage> _stages;

    public VoiceStageService(IMongoClient client, IConfiguration config)
    {
        var db = client.GetDatabase(config["MongoDB:DatabaseName"] ?? "chatverse");
        _stages = db.GetCollection<VoiceStage>("mehfil_voice_stages");
    }

    public static string LiveKitRoom(string roomId) => $"mehfil-voice-{roomId}";

    public async Task<VoiceStage> GetOrCreateAsync(string roomId)
    {
        var now = DateTime.UtcNow;
        return await _stages.FindOneAndUpdateAsync(
            s => s.RoomId == roomId,
            Builders<VoiceStage>.Update
                .SetOnInsert(s => s.SpeakerCap, DefaultCap)
                .SetOnInsert(s => s.Speakers, new List<VoiceStageSpeaker>())
                .SetOnInsert(s => s.Hands, new List<VoiceStageHand>())
                .SetOnInsert(s => s.UpdatedAt, now),
            new FindOneAndUpdateOptions<VoiceStage> { IsUpsert = true, ReturnDocument = ReturnDocument.After });
    }

    public async Task RaiseHandAsync(string roomId, string userId, string username)
    {
        await GetOrCreateAsync(roomId);
        // Only if not already speaking and not already in the queue.
        var filter = Builders<VoiceStage>.Filter.And(
            Builders<VoiceStage>.Filter.Eq(s => s.RoomId, roomId),
            Builders<VoiceStage>.Filter.Not(Builders<VoiceStage>.Filter.ElemMatch(s => s.Speakers, x => x.UserId == userId)),
            Builders<VoiceStage>.Filter.Not(Builders<VoiceStage>.Filter.ElemMatch(s => s.Hands, x => x.UserId == userId)));
        await _stages.UpdateOneAsync(filter, Builders<VoiceStage>.Update
            .Push(s => s.Hands, new VoiceStageHand { UserId = userId, Username = username, RaisedAt = DateTime.UtcNow })
            .Set(s => s.UpdatedAt, DateTime.UtcNow));
    }

    public async Task LowerHandAsync(string roomId, string userId) =>
        await _stages.UpdateOneAsync(s => s.RoomId == roomId, Builders<VoiceStage>.Update
            .PullFilter(s => s.Hands, h => h.UserId == userId)
            .Set(s => s.UpdatedAt, DateTime.UtcNow));

    /// <summary>Put someone on stage if a slot is free. False = stage full
    /// (or they're already up there).</summary>
    public async Task<bool> TryAddSpeakerAsync(string roomId, string userId, string username)
    {
        await GetOrCreateAsync(roomId);
        var filter = new BsonDocument
        {
            { "_id", roomId },
            { "speakers.userId", new BsonDocument("$ne", userId) },
            { "$expr", new BsonDocument("$lt", new BsonArray { new BsonDocument("$size", "$speakers"), "$speakerCap" }) },
        };
        var update = Builders<VoiceStage>.Update
            .Push(s => s.Speakers, new VoiceStageSpeaker { UserId = userId, Username = username, Since = DateTime.UtcNow })
            .PullFilter(s => s.Hands, h => h.UserId == userId)
            .Set(s => s.UpdatedAt, DateTime.UtcNow);
        var r = await _stages.UpdateOneAsync(filter, update);
        return r.ModifiedCount == 1;
    }

    public async Task<bool> RemoveSpeakerAsync(string roomId, string userId)
    {
        var r = await _stages.UpdateOneAsync(
            Builders<VoiceStage>.Filter.And(
                Builders<VoiceStage>.Filter.Eq(s => s.RoomId, roomId),
                Builders<VoiceStage>.Filter.ElemMatch(s => s.Speakers, x => x.UserId == userId)),
            Builders<VoiceStage>.Update
                .PullFilter(s => s.Speakers, x => x.UserId == userId)
                .Set(s => s.UpdatedAt, DateTime.UtcNow));
        return r.ModifiedCount == 1;
    }

    /// <summary>Change the cap. Lowering it doesn't drop people already
    /// speaking — new approvals wait until the stage is under the cap.</summary>
    public async Task SetCapAsync(string roomId, int cap)
    {
        await GetOrCreateAsync(roomId);
        await _stages.UpdateOneAsync(s => s.RoomId == roomId, Builders<VoiceStage>.Update
            .Set(s => s.SpeakerCap, Math.Clamp(cap, 1, MaxCap))
            .Set(s => s.UpdatedAt, DateTime.UtcNow));
    }

    public async Task ClearAsync(string roomId) =>
        await _stages.DeleteOneAsync(s => s.RoomId == roomId);
}
