using System.Globalization;
using System.Resources;

namespace Contracts;

public static class Messages
{
    public static string Label(string culture) =>
        new ResourceManager(typeof(Messages)).GetString("Label", CultureInfo.GetCultureInfo(culture))!;
}
