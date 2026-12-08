namespace Sociallis.Totem.Api.Payments;

internal sealed record DonationInput(string Nome, string Cpf, string Celular, bool AceitaComunicacao, long ValorCentavos)
{
    public static DonationInput Normalize(CreateDonationRequest request)
    {
        var name = request.Nome?.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 150 || name.Any(char.IsControl))
            throw new ApiException(400, "nome_invalido", "Informe um nome com até 150 caracteres.");

        var cpf = NormalizeDigits(request.Cpf, ".-");
        if (!ValidCpf(cpf)) throw new ApiException(400, "cpf_invalido", "Informe um CPF válido.");

        var phone = NormalizeDigits(request.Celular, " ()-");
        if (phone.Length is not (10 or 11))
            throw new ApiException(400, "celular_invalido", "Informe o telefone brasileiro com DDD e 10 ou 11 dígitos.");

        if (request.Valor is <= 0 or > 999999.99m || decimal.Round(request.Valor, 2) != request.Valor)
            throw new ApiException(400, "valor_invalido", "Informe um valor entre R$ 0,01 e R$ 999.999,99, com até duas casas decimais.");

        return new DonationInput(name, cpf, phone, request.AceitaReceberComunicacao, decimal.ToInt64(request.Valor * 100m));
    }

    private static string NormalizeDigits(string? input, string separators)
    {
        var value = input?.Trim();
        if (string.IsNullOrEmpty(value) || value.Length > 20 || value.Any(character => !char.IsAsciiDigit(character) && !separators.Contains(character)))
            return string.Empty;
        return new string(value.Where(char.IsAsciiDigit).ToArray());
    }

    private static bool ValidCpf(string cpf)
    {
        if (cpf.Length != 11 || cpf.All(digit => digit == cpf[0])) return false;
        return cpf[9] - '0' == CheckDigit(cpf, 9) && cpf[10] - '0' == CheckDigit(cpf, 10);
    }

    private static int CheckDigit(string cpf, int length)
    {
        var sum = 0;
        for (var index = 0; index < length; index++)
            sum += (cpf[index] - '0') * (length + 1 - index);
        var digit = sum * 10 % 11;
        return digit == 10 ? 0 : digit;
    }
}
