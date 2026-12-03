using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace VideoRental.Catalog.Bll.Caching;

/* =============================================================================
   Схема ключів кешу (Лаб. 06, Частина 2.2).

   Ключі ПЕРЕДБАЧУВАНІ: за подією запису завжди можна сказати, які ключі
   застаріли, і видалити саме їх. Префікс "catalog:" ізолює ключі Каталогу від
   ключів інших сервісів у спільному Redis (rentals:..., reviews:...,
   aggregator:...).

     catalog:movie:{id}                    — картка фільму
     catalog:genres:all                    — довідник жанрів
     catalog:directors:all                 — довідник режисерів
     catalog:movies:list:version           — ВЕРСІЯ всіх списків фільмів
     catalog:movies:list:v{ver}:{hash}     — сторінка списку з фільтрами

   Масова інвалідація списків: замість пошуку й видалення всіх сторінок за
   шаблоном (KEYS/SCAN у Redis — дорого) збільшується ВЕРСІЯ. Старі сторінки
   стають недосяжними й самі зникають після свого короткого TTL.
   ============================================================================= */

public static class CacheKeys
{
    public const string Prefix = "catalog:";

    public static string Movie(long id) => $"{Prefix}movie:{id}";

    public const string GenresAll = Prefix + "genres:all";

    public const string GenreStats = Prefix + "genres:stats";

    public const string DirectorsAll = Prefix + "directors:all";

    public const string MovieListVersion = Prefix + "movies:list:version";

    /// <summary>
    /// Ключ сторінки списку: версія + короткий хеш параметрів запиту
    /// (фільтри, сортування, сторінка). Сирі параметри в ключ не потрапляють —
    /// пошуковий рядок міг би зробити ключ довільно довгим.
    /// </summary>
    public static string MovieList(long version, object query)
    {
        var json = JsonSerializer.Serialize(query);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)))[..16];
        return $"{Prefix}movies:list:v{version}:{hash.ToLowerInvariant()}";
    }

    public static string OutOfStock(long version) => $"{Prefix}movies:list:v{version}:out-of-stock";

    public static string TopByGenre(long version, string slug, int take) =>
        $"{Prefix}movies:list:v{version}:genre:{slug}:top{take}";
}
