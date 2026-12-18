namespace Amarin.Core;

public static class ProviderMoney
{
    /// <summary>Доллары по заданному человеком числу рублей за доллар; без курса цены в долларах нет.</summary>
    public static decimal? ToUsd(decimal rubles, decimal? rate)
    {
        if (rubles < 0m || rate is not > 0m)
        {
            return null;
        }

        try
        {
            return rubles / rate.Value;
        }
        catch (OverflowException)
        {
            return null;
        }
    }
}
