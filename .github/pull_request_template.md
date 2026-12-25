Closes #

<!-- What this pull request changes, and why. -->

## Checklist
- [ ] The gate passes: `dotnet build Pug.Schedula.slnx -warnaserror -m:1` with no warnings, and
      `dotnet test tests/Pug.Schedula.Tests` on SQLite and Postgres.
- [ ] If the store's SQL needs a new or changed table, column or index: a schema plan adds it, with the
      same plan and step names on both providers, each step with a deploy, a verify that raises an error
      on failure, and a rollback that is the exact inverse of the deploy
      ([docs/schema-steps.md](https://github.com/NDWX/Pug.Schedula/blob/develop/docs/schema-steps.md)).
- [ ] If a plan that no release has shipped was edited: named here, so development databases that
      applied its earlier form get recreated.
- [ ] No step of a tagged release (`schedula-vX.Y.Z`) changed, a release's marker files under
      `Schema/releases/` included (`SchemaLockTests` and the test stage of `build/build.ps1` pass). On a
      release branch, an edit of the release being prepared is named here, and its lock lines were
      replaced with those `SchemaLockTests` printed.
- [ ] Docs, `CLAUDE.md` and `docs/DECISIONS.md` are updated where behaviour or a decision changed.
