using Dapper;
using Worklapse.Core.Storage;

// Dapper's calls in this assembly are replaced at build time with generated code (Dapper.AOT), which needs no
// reflection, so they work compiled ahead of time. Columns fill members by name, ignoring case and underscores
// (snake_case columns, PascalCase members); days are yyyy-MM-dd text.
//
// Dapper.AOT can't fill value tuples (QueryByPosition does) or types private to their class: it would leave those
// calls to Dapper, which fails compiled ahead of time, so .editorconfig makes them errors. It also leaves calls made
// inside a constructor to Dapper, without a word: make those in a method. BindTupleByName(false): tuples go by column
// order, as Dapper fills them (it says so; Dapper.AOT asks).
[module: DapperAot]
[module: BindTupleByName(false)]
[module: TypeHandler(typeof(DateOnly), typeof(DayHandler))]
