using Dapper;

// Dapper's calls in this assembly are replaced at build time with generated code (Dapper.AOT), which needs no
// reflection, so they work compiled ahead of time. See Worklapse.Core's DapperAot.cs for what it can't do.
[module: DapperAot]
[module: BindTupleByName(false)]
