namespace Ap4.Core;

public static class Vat
{
    public const decimal Rate = 7m;
    static decimal R2(decimal d) => Math.Round(d, 2, MidpointRounding.AwayFromZero);

    /// <summary>Split an amount into base, VAT and total. mode: incl (amount includes VAT) | excl | anything else = no VAT.
    /// A tax invoice may round by a satang or so, hence vatTyped.
    /// allowLess: only part of the amount may carry VAT (a bill with mixed items).</summary>
    public static (decimal Base, decimal Vat, decimal Total) Split(decimal amount, string mode, decimal? vatTyped = null, bool allowLess = false)
    {
        amount = R2(amount);
        if (mode is not ("incl" or "excl")) return (amount, 0, amount);
        var vat = R2(mode == "incl" ? amount * Rate / (100 + Rate) : amount * Rate / 100);
        if (vatTyped is decimal t)
        {
            if (allowLess && R2(t) > vat + 1 && vat >= 0) throw new Exception($"VAT ที่กรอกมากกว่า 7% ของยอดเงิน (ไม่เกิน {vat:#,0.00} บาท)");
            if (!allowLess && Math.Abs(R2(t) - vat) > 1) throw new Exception($"VAT ที่กรอกต่างจากที่คำนวณได้ ({vat:#,0.00}) เกิน 1 บาท");
            vat = R2(t);
        }
        return mode == "incl" ? (amount - vat, vat, amount) : (amount, vat, amount + vat);
    }
}
