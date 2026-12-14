using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeskBox.Models;
using DeskBox.Services.CustomWidgets;

namespace DeskBox.Services;

// This digest detects edits. It never grants provenance or permissions.
internal static class OfficialWidgetInstallation
{
    internal static string Fingerprint(string manifest, string? logic, CustomWidgetLocaleCatalog? locales)
    {
        var root = JsonNode.Parse(manifest)!.AsObject();
        root.Remove("createdAtUtc");
        root.Remove("updatedAtUtc");
        if (root["isCustomized"]?.GetValueKind() == JsonValueKind.False) root.Remove("isCustomized");
        string manifestHash = CustomWidgetCatalogSignatureVerifier.ComputeCanonicalJsonHash(root.ToJsonString());
        string logicHash = Hash(string.IsNullOrWhiteSpace(logic) ? "" : logic.Replace("\r\n", "\n", StringComparison.Ordinal));
        string localesHash = CustomWidgetCatalogSignatureVerifier.ComputeLocalesAstSha256(locales);
        return Hash($"{manifestHash}\n{logicHash}\n{localesHash}");
    }

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    // Last public build before install receipts. Generated from v1.6.2:src/DeskBox/Assets/CustomWidgets/Templates
    // with Fingerprint(ApplyCultureSpecificOfficialTemplateDefaults(...), logic, locales).
    // Keep the exact historical variants. Do not treat arbitrary older version numbers as originals.
    internal static bool IsLegacyOriginal(string digest) => digest is
           "f185d644359d1fde6f66cf22ceb74b3d8543a698e05497a9d1b579ff01ba429d" // agent-hud zh-CN
        or "c1e66fbd00a9a6749f55966e3e670adfb8afe06bd90f1be3b5f0a8f383149e70" // ai-inbox zh-CN
        or "a3ef4fa41a77192667bd9a552bef0d284d59407567ae8f96535304f8aa236c05" // ai-pulse ar-SA
        or "52e6ad7dc67071c4040053db0a5d1f375ce250710a236b3facb1acfe4502ed20" // ai-pulse bn-BD
        or "58f6328feede6937d4d1e6bc4ded088e28526517926761778639f432151818a5" // ai-pulse de-DE
        or "8d3325834ecb29018b5316fb0ce1448ac08b16e7db9ed06bbfc386bd53e8f633" // ai-pulse en-GB
        or "86767ad80c1c1818f3b7c327f53d041483132e2375f917ed701b253ecb6539d1" // ai-pulse en-US
        or "fff70a9e10e8f352573627dfd7533241155be5588337511957d6bfd1fc0b66e6" // ai-pulse hi-IN
        or "b30456592415e2797b8f64c72e5e10e88dc285b8a439d2997f3c68fef58c9891" // ai-pulse ja-JP
        or "a4d845410d6b514756ffd7de2588f957fb23bbf15b044024f22cc588583e3c19" // ai-pulse ko-KR
        or "2284514b0d987ba7c2852321c15fc0e10ea1ebabca08e4e0fa3549efe09d1dce" // ai-pulse pt-BR
        or "51c113aab8859f8d6390215ffeb8b1df2b85320763458c84de638280ec09e9de" // ai-pulse ru-RU
        or "49da2d843f6c62018848e36316485d130937444fb6d1b7598c3dde5efd5f9ab7" // ai-pulse tr-TR
        or "b78e537413bb63e94d553217c8e17cead80b05d0bafa0bcf58984973cd8724fc" // ai-pulse zh-CN
        or "6c971bce6d8917ed7ebe0f7ceffb621a5b61c42e472ff1e8c872835a8eaa5a6d" // ai-pulse zh-HK
        or "586e78ec169a7c3422e830e4568c9abdcf7a0106001add8fd20d349a49a098d7" // ai-pulse zh-TW
        or "ae1fe05362cc63676f7bcd83e91f2dea9da9bc2fb62648e66cc52b1be654b796" // countdown zh-CN
        or "1f453d5796a92682c4c3fe7dbd05e30ce7dd35c3449f26ef135648130b29cc4f" // dev-toolbox zh-CN
        or "1bf3799027fd7566d841e90d3839382356b1788b8391c8c578b6814281d34430" // focus-dial zh-CN
        or "423a7e8a749da3aa38e7c1767da1512487d9df989dc4a6ce6d2ebe226476bd4d" // hydration zh-CN
        or "646faba98639aaa942f567ddb83c5e9b72fae601281f405d1fd85a6703c74ca6" // news-rss en-US
        or "b61b39dca3764ceb8a788fc56da274929119eb9d105f12a0a64f19268d3b7dad" // news-rss zh-CN
        or "b3903bd0f284972ef4986cf01ed62e4bc6afab4d29c9a5ed2b736937c23da828" // pomodoro zh-CN
        or "cc7b61065a1014e59155fa564b3136c8dec05a1041fdf85d9a50af9cb155c726" // snippet-grid zh-CN
        or "bf0e2a48430b5c11f0a2d2eebc9744da18f407dfc7ae34bdc7ec070b87b9bd23" // sys-pulse zh-CN
        or "71e150b3d473408a1ebd3d7f2d91b8694834601b05c864171d7f0153e27b6b8e" // todo-agenda zh-CN
        or "efcca4d1db9a3c2ca1a8a94a742170b57e53e79a05e2c878c7c31d7fec4b51a2" // weather-desk zh-CN
        or "7269a56a3335507f2bd57491f0617a2b96ca2f54a4cf2b11f178909289591359"; // world-clock zh-CN
}
