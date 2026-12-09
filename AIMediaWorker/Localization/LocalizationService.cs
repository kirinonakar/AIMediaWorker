using AIMediaWorker.Settings;
using Microsoft.Windows.Globalization;
using System.Globalization;
using System.Linq;
using Windows.ApplicationModel.Resources.Core;
using Windows.System.UserProfile;

namespace AIMediaWorker.Localization;

public static class LocalizationService
{
    public static string ToLanguageTag(AppLanguage language)
    {
        if (language == AppLanguage.Default)
        {
            var systemLanguage = GetSystemLanguage();
            return systemLanguage.StartsWith("ko", StringComparison.OrdinalIgnoreCase) ? "ko-KR"
                : systemLanguage.StartsWith("ja", StringComparison.OrdinalIgnoreCase) ? "ja-JP"
                : "en-US";
        }
        return language switch { AppLanguage.Korean => "ko-KR", AppLanguage.Japanese => "ja-JP", _ => "en-US" };
    }

    public static void Apply(AppLanguage language)
    {
        var tag = ToLanguageTag(language);
        ApplicationLanguages.PrimaryLanguageOverride = tag;
        ResourceContext.SetGlobalQualifierValue("Language", tag);
    }

    // Shared projects (AIMediaWorker.Core) cannot use the WinUI resource stack, so they read
    // their user-facing text through UserMessageSource and this resolver.
    static LocalizationService() => UserMessageSource.Resolver = ResolveResource;

    public static string Get(string key) => UserMessageSource.Get(key);

    private static string? ResolveResource(string key)
    {
        try
        {
            var resourcePath = key.Replace('.', '/');
            return ResourceManager.Current.MainResourceMap.GetValue($"Resources/{resourcePath}", ResourceContext.GetForViewIndependentUse())?.ValueAsString;
        }
        catch
        {
            return null;
        }
    }

    private static string GetSystemLanguage()
    {
        try
        {
            return GlobalizationPreferences.Languages.FirstOrDefault() ?? CultureInfo.CurrentUICulture.Name;
        }
        catch
        {
            return CultureInfo.CurrentUICulture.Name;
        }
    }
}
