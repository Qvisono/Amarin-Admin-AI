namespace Amarin.AdminAI.Tests;

// Прежде каждый тест перечислял пункты сам, и при смене состава навигации тесты расходились
// с ней по одному: забытый пункт молча выпадал из проверки «заголовок в одной точке».
internal static class SettingsNavNames
{
    public static readonly string[] All =
    [
        "NavGeneral", "NavAppearance", "NavProfile",
        "NavModels", "NavPrompts", "NavInstructions", "NavAutomation",
        "NavSecurity", "NavKey", "NavData", "NavAbout"
    ];
}
