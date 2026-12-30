namespace MiniRust.Syntax;

public enum TokenKind
{
    // 字面量与标识符
    IntLit, FloatLit, StringLit, CharLit, Ident,

    // 关键字
    KwFn, KwLet, KwStruct, KwTrait, KwImpl, KwFor, KwIf, KwElse,
    KwReturn, KwBreak, KwContinue, KwSelf, KwTrue, KwFalse, KwIs, KwAs, KwDyn,
    KwU8, KwI32, KwI64, KwF64, KwString, KwBool,

    // 标点
    LParen, RParen, LBracket, RBracket, LBrace, RBrace,
    Comma, Semi, Colon, Dot, DotDot, DotDotEq, ThinArrow, FatArrow,

    // 运算符
    Assign, Plus, Minus, Star, Slash, Percent,
    PlusEq, MinusEq, StarEq, SlashEq, PercentEq, ShlEq, ShrEq,
    EqEq, BangEq, Lt, Gt, LtEq, GtEq,
    AndAnd, OrOr, Bang, Amp, Pipe, Caret, Shl, Shr,

    // 结束
    Eof,
}
