using System.Reflection;
using Jellyfin.Plugin.Mangarr.Sync;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Xunit;

namespace Jellyfin.Plugin.Mangarr.Tests;

public class LocalLibraryTests
{
    [Fact]
    public void UnLivreAjoutePendantLaLectureEstVuEnsuite()
    {
        var items = DispatchProxy.Create<ILibraryManager, Items>();
        var library = new LocalLibrary(items, null!, null!);
        ((Items)(object)items).DuringFirstQuery = library.Forget;

        Assert.Single(library.Books());
        Assert.Equal(2, library.Books().Count);
        Assert.Same(library.Books(), library.Books()); // la liste complète est gardée
    }

    /// <summary>Bibliothèque où un second livre arrive pendant la première requête.</summary>
    public class Items : DispatchProxy
    {
        private int _queries;

        public Action? DuringFirstQuery { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Assert.Equal(nameof(ILibraryManager.GetItemList), targetMethod!.Name);
            if (++_queries == 1)
            {
                DuringFirstQuery!();
            }

            return Enumerable.Range(1, Math.Min(_queries, 2)).Select(BaseItem (i) => new Book { Path = $"/mangas/Titre/{i}.cbz" }).ToList();
        }
    }
}
