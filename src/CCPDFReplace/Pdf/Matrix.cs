// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Markus Debus, CITRO Computer. GPL-3.0-or-later with an additional attribution term
// according to GPLv3 section 7(b), see LICENSE and NOTICE.

namespace CCPDFReplace.Pdf;

/// <summary>
/// A PDF transformation matrix, written in a content stream as six numbers "a b c d e f".
///
/// It stands for the 3x3 matrix
/// <code>
///     | a  b  0 |
///     | c  d  0 |
///     | e  f  1 |
/// </code>
/// PDF uses ROW vectors: a point (x, y) is turned into a row vector [x y 1] and multiplied from the LEFT:
/// <code>
///     [x' y' 1] = [x y 1] * M      that is      x' = a*x + c*y + e
///                                                y' = b*x + d*y + f
/// </code>
/// The matrix can scale (a, d), rotate and skew (a, b, c, d) and move (e, f; a plain translation is
/// a=1, b=0, c=0, d=1). Because of the row-vector convention, "apply M1 first, then M2" is written
/// <c>M1 * M2</c> - the opposite order of the column-vector convention that is common in mathematics.
/// </summary>
public struct Matrix
{
    public double A, B, C, D, E, F;

    /// <summary>The identity matrix (no change).</summary>
    public static Matrix Identity => new Matrix { A = 1, B = 0, C = 0, D = 1, E = 0, F = 0 };

    /// <summary>
    /// Returns <paramref name="m1"/> * <paramref name="m2"/>: the transformation that applies m1 FIRST and
    /// then m2.
    /// </summary>
    /// <remarks>
    /// This is how the PDF operators combine matrices:
    /// <list type="bullet">
    ///   <item><c>a b c d e f cm</c>: <c>CTM = M(cm) * CTM</c>. A newly given matrix applies first, the
    ///         existing transformation afterwards.</item>
    ///   <item><c>Td</c>: <c>Tlm = Translate(tx, ty) * Tlm</c>.</item>
    ///   <item>Text space to device space: <c>Tm * CTM</c>.</item>
    /// </list>
    /// </remarks>
    public static Matrix Multiply(Matrix m1, Matrix m2)
    {
        return new Matrix
        {
            A = m1.A * m2.A + m1.B * m2.C,
            B = m1.A * m2.B + m1.B * m2.D,
            C = m1.C * m2.A + m1.D * m2.C,
            D = m1.C * m2.B + m1.D * m2.D,
            E = m1.E * m2.A + m1.F * m2.C + m2.E,
            F = m1.E * m2.B + m1.F * m2.D + m2.F
        };
    }

    /// <summary>Transforms the point (x, y) with this matrix.</summary>
    public (double x, double y) Apply(double x, double y)
    {
        return (x * A + y * C + E, x * B + y * D + F);
    }
}
