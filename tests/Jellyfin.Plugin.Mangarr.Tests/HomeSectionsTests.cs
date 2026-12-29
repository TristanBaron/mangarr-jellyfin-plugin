using System.Text.Json;
using Jellyfin.Plugin.HomeScreenSections;
using Jellyfin.Plugin.Mangarr.Web;
using Xunit;

namespace Jellyfin.Plugin.Mangarr.Tests
{
    public sealed class HomeSectionsTests
    {
        [Fact]
        public void LesTroisRangeesSontDeclarees()
        {
            PluginInterface.Sections.Clear();

            Assert.True(HomeSectionsService.Register(typeof(PluginInterface).Assembly));
            Assert.Equal(
                [("Mangarr-popular", "Mangas populaires"), ("Mangarr-recommendations", "Mangas recommandés pour toi"), ("Mangarr-updates", "Mangas mis à jour récemment")],
                PluginInterface.Sections.Select(s => (s.GetProperty("id").GetString()!, s.GetProperty("displayText").GetString()!)));
        }

        [Fact]
        public void SansHomeScreenSectionsRienNEstDeclare()
        {
            Assert.False(HomeSectionsService.Register(typeof(HomeSectionsService).Assembly));
            Assert.False(HomeSectionsService.IsConfigured(typeof(HomeSectionsService).Assembly));
            Assert.False(HomeSectionsService.Registered);
            Assert.False(HomeSectionsService.Managed);
        }

        [Theory]
        [InlineData(true, "Mangarr-popular", true)]
        [InlineData(true, "MyMedia", false)] // réglages pas encore enregistrés avec les rangées
        [InlineData(false, "Mangarr-popular", true)] // « activé par défaut » décoché : chacun peut quand même l'utiliser
        public void SesReglagesNeServentQuUneFoisEnregistres(bool enabled, string section, bool expected)
        {
            HomeScreenSectionsPlugin.Instance = new HomeScreenSectionsPlugin
            {
                Configuration = new FakeConfiguration { Enabled = enabled, SectionSettings = [new FakeSection { SectionId = section }] }
            };

            Assert.Equal(expected, HomeSectionsService.IsConfigured(typeof(HomeScreenSectionsPlugin).Assembly));
        }
    }
}

// Mêmes noms et mêmes membres que Home Screen Sections, appelé par réflexion.
namespace Jellyfin.Plugin.HomeScreenSections
{
    public static class PluginInterface
    {
        public static List<JsonElement> Sections { get; } = [];

        public static void RegisterSection(FakeJObject rawPayload) => Sections.Add(rawPayload.Value);
    }

    public sealed record FakeJObject(JsonElement Value)
    {
        public static FakeJObject Parse(string json) => new(JsonDocument.Parse(json).RootElement);
    }

    public sealed class HomeScreenSectionsPlugin
    {
        public static HomeScreenSectionsPlugin Instance { get; set; } = null!;

        public required FakeConfiguration Configuration { get; init; }
    }

    public sealed class FakeConfiguration
    {
        public bool Enabled { get; init; }

        public FakeSection[] SectionSettings { get; init; } = [];
    }

    public sealed class FakeSection
    {
        public string SectionId { get; init; } = string.Empty;
    }
}
