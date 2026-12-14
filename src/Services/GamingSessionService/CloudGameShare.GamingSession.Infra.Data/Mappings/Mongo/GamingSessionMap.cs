using CloudGameShare.GamingSession.Domain.Sessions;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;
using CloudGameShare.Domain.Core.Models;
using System.Reflection;

namespace CloudGameShare.GamingSession.Infra.Data.Mappings.Mongo;

internal static class GamingSessionMap
{
    public static void Configure()
    {
        BsonClassMap.TryRegisterClassMap<Entity<Guid>>(map =>
        {
            map.AutoMap();
            map.MapIdMember(entity => entity.Id).SetSerializer(new GuidSerializer(GuidRepresentation.Standard));
            map.UnmapMember(entity => entity.DomainEvents);
        });
        BsonClassMap.TryRegisterClassMap<GameSession>(map =>
        {
            map.SetIgnoreExtraElements(true);
            foreach (var property in typeof(GameSession).GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                map.MapMember(property);
            map.MapConstructor(typeof(GameSession).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic,
                null, Type.EmptyTypes, null)!);
            map.MapMember(session => session.GameId).SetSerializer(new GuidSerializer(GuidRepresentation.Standard));
        });
    }
}
