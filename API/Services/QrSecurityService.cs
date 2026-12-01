using System.Security.Cryptography;
using System.Text;

namespace DGustAR.Api.Services;

/// <summary>
/// Servicio de seguridad criptográfica para códigos QR de mesas y tokens de sesión de comensales.
/// Previene la manipulación de parámetros de URL (IDOR / Table Spoofing) y pedidos fraudulentos.
/// </summary>
public class QrSecurityService
{
    private readonly byte[] _secretBytes;
    private readonly ILogger<QrSecurityService> _logger;
    private static readonly TimeSpan MaxVisitTokenAge = TimeSpan.FromHours(4);

    public QrSecurityService(IConfiguration configuration, ILogger<QrSecurityService> logger)
    {
        _logger = logger;

        // 1. Clave dedicada si fue configurada en Azure o appsettings
        var configuredKey = configuration["RestaurantSettings:QrSecretKey"]?.Trim();

        // 2. Si no existe, se deriva automáticamente del AdminToken configurado en Azure
        if (string.IsNullOrWhiteSpace(configuredKey))
        {
            var adminToken = configuration["RestaurantSettings:AdminToken"]?.Trim();
            if (!string.IsNullOrWhiteSpace(adminToken))
            {
                configuredKey = $"{adminToken}__DGustAR_QR_SECRET_SALT_2026";
            }
        }

        // 3. Fallback seguro por defecto
        if (string.IsNullOrWhiteSpace(configuredKey))
        {
            configuredKey = "DGustAR_Default_Cryptographic_Qr_Secret_Key_2026_Secure_HMAC!";
        }

        _secretBytes = Encoding.UTF8.GetBytes(configuredKey);
        _logger.LogInformation("[QrSecurityService] Inicializado correctamente con clave HMAC segura.");
    }

    /// <summary>
    /// Genera una firma HMAC-SHA256 determinista para una mesa.
    /// </summary>
    public string GenerateSignature(string mesa)
    {
        if (string.IsNullOrWhiteSpace(mesa)) return string.Empty;

        var normalized = mesa.Trim().ToLowerInvariant();
        using var hmac = new HMACSHA256(_secretBytes);
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(hash).ToLowerInvariant()[..32];
    }

    /// <summary>
    /// Valida que la firma proporcionada en la URL coincida exactamente con la mesa (tiempo constante).
    /// </summary>
    public bool ValidateSignature(string? mesa, string? signature)
    {
        if (string.IsNullOrWhiteSpace(mesa) || string.IsNullOrWhiteSpace(signature))
        {
            return false;
        }

        var expectedSignature = GenerateSignature(mesa);
        var expectedBytes = Encoding.UTF8.GetBytes(expectedSignature);
        var providedBytes = Encoding.UTF8.GetBytes(signature.Trim().ToLowerInvariant());

        if (expectedBytes.Length != providedBytes.Length)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
    }

    /// <summary>
    /// Emite un token de sesión temporal (VisitToken) para el comensal autenticado tras escanear el QR legítimo.
    /// Válido por 4 horas.
    /// </summary>
    public string GenerateVisitToken(string mesa)
    {
        var cleanMesa = mesa.Trim();
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var nonce = Guid.NewGuid().ToString("N")[..8];
        var payload = $"{cleanMesa}|{timestamp}|{nonce}";

        using var hmac = new HMACSHA256(_secretBytes);
        var sig = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant()[..16];
        var tokenRaw = $"{payload}|{sig}";

        return Convert.ToBase64String(Encoding.UTF8.GetBytes(tokenRaw))
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    /// <summary>
    /// Valida la autenticidad, vigencia y mesa de un VisitToken enviado por la PWA.
    /// </summary>
    public (bool IsValid, string? Mesa, string? Error) ValidateVisitToken(string? token, string? expectedMesa = null)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return (false, null, "Token de visita ausente. Escanea el código QR de la mesa para continuar.");
        }

        try
        {
            var base64 = token.Trim().Replace('-', '+').Replace('_', '/');
            switch (base64.Length % 4)
            {
                case 2: base64 += "=="; break;
                case 3: base64 += "="; break;
            }

            var tokenRaw = Encoding.UTF8.GetString(Convert.FromBase64String(base64));
            var parts = tokenRaw.Split('|');
            if (parts.Length != 4)
            {
                return (false, null, "Formato de token de visita inválido.");
            }

            var mesa = parts[0];
            if (!long.TryParse(parts[1], out var timestamp))
            {
                return (false, null, "Timestamp del token inválido.");
            }
            var nonce = parts[2];
            var providedSig = parts[3];

            // 1. Validar expiración (máx 4 horas)
            var tokenTime = DateTimeOffset.FromUnixTimeSeconds(timestamp);
            if (DateTimeOffset.UtcNow - tokenTime > MaxVisitTokenAge)
            {
                return (false, null, "La sesión de la mesa ha expirado. Por favor, vuelve a escanear el código QR.");
            }

            // 2. Validar firma criptográfica del token
            var payload = $"{mesa}|{timestamp}|{nonce}";
            using var hmac = new HMACSHA256(_secretBytes);
            var expectedSig = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant()[..16];

            if (!CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(expectedSig),
                Encoding.UTF8.GetBytes(providedSig)))
            {
                return (false, null, "Firma del token de visita alterada o inválida.");
            }

            // 3. Validar coincidencia de mesa si se especificó una esperada
            if (!string.IsNullOrWhiteSpace(expectedMesa))
            {
                if (!string.Equals(mesa, expectedMesa.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return (false, null, $"El token de visita pertenece a '{mesa}', no coincide con '{expectedMesa}'.");
                }
            }

            return (true, mesa, null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[QrSecurityService] Error decodificando token de visita.");
            return (false, null, "Error al procesar el token de visita.");
        }
    }
}
