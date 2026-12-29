using Jellyfin.Plugin.Mangarr.Mangarr;
using Xunit;

namespace Jellyfin.Plugin.Mangarr.Tests;

/// <summary>Un manga populaire n'ouvre une fiche que si son titre désigne une seule œuvre.</summary>
public sealed class MatchTests
{
    [Theory]
    [InlineData("Kaiju No.8")]
    [InlineData("KAIJŪ no. 8")]
    [InlineData("Kaijuu 8-gou")]
    public void LeTitreExactOuUnAutreTitreSuffit(string title) =>
        Assert.Equal("1", SearchMerger.Find([Fiche(1, "1", "Kaiju No. 8", 2020, others: "Kaijuu 8-gou"), Fiche(1, "2", "Kaiju No. 8: B-Side", 2024)], title)?.Id);

    [Theory]
    [InlineData("Kaiju")]
    [InlineData("!!!")]
    public void UnTitreApprochantNeSuffitPas(string title) =>
        Assert.Null(SearchMerger.Find([Fiche(1, "1", "Kaiju No. 8", 2020), Fiche(1, "2", "???", 2020)], title));

    [Fact]
    public void LHistoireCourteHomonymeEstEcartee()
    {
        // Komi-san : la série n'a ce titre qu'en second, l'histoire courte en premier.
        var found = SearchMerger.Find(
            [Fiche(1, "court", "Komi-san wa Komyushou desu.", 2015, "one_shot"), Fiche(1, "série", "Komi Can't Communicate", 2016, others: "Komi-san wa, Komyushou desu.")],
            "Komi-san wa, Komyushou desu.");

        Assert.Equal("série", found?.Id);
    }

    [Fact]
    public void DeuxOeuvresDuMemeNomRenvoientALaRecherche()
    {
        Assert.Null(SearchMerger.Find([Fiche(1, "a", "Orange", 2012), Fiche(1, "b", "Orange", 2012)], "Orange"));
        Assert.Null(SearchMerger.Find([Fiche(1, "a", "Orange", 2002), Fiche(2, "b", "Orange", 2012)], "Orange"));
        Assert.Null(SearchMerger.Find([Fiche(1, "a", "Orange", 2012), Fiche(2, "b", "Orange", 0)], "Orange"));
    }

    [Fact]
    public void LeTitrePrincipalPasseAvantUnAutreTitre() =>
        Assert.Equal("a", SearchMerger.Find([Fiche(1, "b", "Orange: Future", 2016, others: "Orange"), Fiche(1, "a", "Orange", 2012)], "Orange")?.Id);

    [Fact]
    public void LaMemeOeuvreChezPlusieursFournisseursGardeSonEtat()
    {
        var found = SearchMerger.Find(
            [Fiche(1, "a", "Fire Punch", 2016), Fiche(2, "b", "Fire Punch", 2016) with { Request = new OpenRequest(9, "pending", true) }],
            "Fire Punch");

        Assert.Equal((1, "a", "pending", true), (found!.ModuleId, found.Id, found.RequestStatus, found.RequestedByMe));
    }

    private static LookupCandidate Fiche(long module, string id, string title, int year, string format = "manga", params string[] others) => new()
    {
        ModuleId = module,
        Provider = "p" + module,
        Id = id,
        Title = title,
        Year = year,
        Format = format,
        AltTitles = [.. others]
    };
}
