using System.Runtime.CompilerServices;
using Magnetar.Protocol.Model;
using Quasar.Agent;
using VRage.Game.Entity;
using Xunit;

namespace Quasar.Tests;

public sealed class EntityInspectorTests
{
    [Fact]
    public void RegisteredPreviewModelsAreExcludedBeforeFilteringAndPaging()
    {
        // The game-thread query needs only the engine flags and names for these standalone models.
        MyEntity Model(string name, bool preview)
        {
            var entity = (MyEntity)RuntimeHelpers.GetUninitializedObject(typeof(MyEntity));
            entity.DisplayName = name;
            entity.IsPreview = preview;
            return entity;
        }

        MyEntity[] entities = [Model("Ammo", true), Model("Ammo", false), Model("Relay", false)];
        var result = EntityInspector.Query(entities, new EntityListFilter { Search = "Ammo", Limit = 1 }, false);

        Assert.Equal(2, result.TotalEntityCount);
        Assert.Equal(1, result.TotalCount);
        Assert.Equal("Ammo", Assert.Single(result.Entities).DisplayName);
    }
}
