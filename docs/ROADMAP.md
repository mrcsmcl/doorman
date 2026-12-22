# Doorman — Roteiro das versões 0.3 e 0.4

> Documento de execução. Quem implementar (pessoa ou modelo) lê antes o [AGENTS.md](../AGENTS.md) e o
> [PLAN.md](PLAN.md). Cada fase diz o que fazer, em que branch, o que toca, como verificar e com que mensagem
> commitar. O roteiro da 0.2 (já lançada) está em [roadmap/0.2.md](roadmap/0.2.md).

## Decisões

| Tema | Decisão |
|---|---|
| Repositório | **Público** no GitHub. Nada interno no código, nos testes, nos dados de exemplo, nos prints ou nos docs. |
| Versão | Até a 0.2.2, uma 0.2.X por fase. **Desde 15/12, o resto da 0.3 sai junto na 0.3.0** (a 0.2.3 ficou só na `development`, sem PR). |
| Branches | `development` = integração; trabalho em `feature/<nome>` a partir dela. **`main` nunca recebe commit**: só o merge da `development`. |
| Lançamento | **O merge `development` → `main` lança a versão**: o workflow lê a versão do `Directory.Build.props`, cria a tag `vX.Y.Z` e a release. Ninguém cria tag à mão (fase 3.1). |
| Merge | `feature/*` → `development` com `--no-ff` depois da revisão. `development` → `main` por PR, só com merge commit (nada de squash ou rebase). |
| Commits | Quem implementa **não commita**: deixa as mudanças no worktree e lista os arquivos. O revisor confere e commita. Mensagem em pt-BR, **uma linha, sem corpo, sem coautor**. |
| Push e PR | A cada fase o revisor envia a `development` e abre o PR `development` → `main` (autorizado pelo dono). Título `Versão 0.2.X: <fase>`; corpo curto em pt-BR (o que muda e o que testar), sem atribuição. O merge do PR é do dono, salvo decisão em contrário. |
| Uma release por vez (até a 0.2.2) | Com um PR de release aberto, **nada mais entra na `development`** (o PR se atualiza sozinho e levaria duas fases numa versão). Agentes podem terminar nos worktrees; o merge deles espera. |
| Contratos | Só a fase 3.0 muda `Doorman.Core` e as migrações. Ajuste de contrato depois disso: só o revisor, num commit próprio. |
| Assinatura | **Sem assinatura de código** (decisão do dono). O README mantém o aviso do SmartScreen e a conferência do SHA-256. |
| Senhas em texto aberto | Existe, a pedido do dono, com as travas da fase 3.4. Só pela interface; nunca por MCP, linha de comando ou argumento. |

## Escopo da 0.3.0 (decisão de 16/12)

- **Entram**: 3.0–3.12, 3.14 (com a amostra na prévia do PostgreSQL), 3.17, a correção do alvo de gravação no
  SQL Server e o **Console SQL até a 4.2** (base, editor com execução, grade com edição).
- **Ficam para a 0.4**: 3.13 (trava de custo), 3.15 (MySQL), 3.16 (inglês) e o Console da 4.3 em diante
  (transações manuais, autocomplete, assistente de IA).
- Correções continuam entrando na 0.3.

## Escopo da 0.4.0 (decisão de 22/12)

- **Entram**: 3.13 (trava de custo), 3.15 (MySQL), 4.3 (transações manuais), 4.4 (autocomplete), a correção das
  tabelas bloqueadas e a melhoria visual das telas.
- **Ficam para depois**: 3.16 (inglês), 4.6 e 4.7 (assistente no editor, na branch `feature/assistente-console`) e
  as atualizações do Dependabot. A 4.5 (configuração do assistente) está no código, com as telas escondidas
  (`Visibility="Collapsed"` em `SettingsPage.xaml` e `ConnectionEditorPage.xaml`) até a 4.6 entrar.

## Pendente de decisão do dono

- **winget** (fase 3.17): identificador do pacote; a primeira PR no repositório de manifestos e o token são do dono.
- **README público** (fase 3.16): continua em pt-BR com um `README.en.md`, ou o inverso.

---

## Regras que valem para todas as fases

**Isolamento dos dados reais.** Duas funções novas leem e gravam fora da pasta de dados. Os agentes rodam
dentro de uma IA cuja própria configuração MCP fica nesses arquivos, então:

- Nunca ler, listar ou gravar o tnsnames real (`~\.oracle`, `TNS_ADMIN`, `ORACLE_HOME`) nem as configurações
  reais das IAs (`~\.claude.json`, `%APPDATA%\Claude`, `~\.cursor`, `%APPDATA%\Code\User`, `~\.codex`,
  `~\.gemini`). Nem para "só conferir".
- A fase 3.2 cria `--tns-root <pasta>` (substitui as pastas procuradas) e a 3.5 cria
  `--client-config-root <pasta>` (substitui a pasta do usuário, `%APPDATA%` e `%LOCALAPPDATA%`; com ela,
  nenhum programa externo é chamado). Testes injetam as pastas; testes manuais usam as flags com pastas em
  `C:\Temp\doorman-<fase>`.
- Prints só com `--dev-seed` e arquivos fictícios. Nada de nome de banco, host ou usuário real.
- Doorman de teste sempre com `--data-dir` e `--port` próprios (7495–7499, um por agente ativo).

**Formatos de arquivo.** `.doorman`, backup completo e JSON têm `format` e `version`. Leitores ignoram campo
desconhecido; escritores nunca perdem campo. Um teste por reflexão passa **toda** propriedade de
`ConnectionProfile`, `ConnectionRules`, `AiClient` e `SavedQuery` por ida e volta em cada formato que a leva e
falha quando alguém acrescenta um campo e esquece um formato.

**Segurança.** Toda chamada de IA passa pelo `QueryGateway` (regras de esquema, tabelas bloqueadas, cliente
somente leitura, limite de pedidos, histórico). Nenhum log de SQL, senha, token ou resultado. Senha em
memória só o tempo necessário.

---

## Fases

| Fase | O quê | Branch | Toca em | Depende de |
|---|---|---|---|---|
| 3.0 | Contratos v3 e migração 3 | `feature/contratos-v3` | Core, Storage, fakes | — |
| 3.1 | Release no merge para `main` e proteção da `main` | `feature/release-no-merge` | `.github/`, `.githooks/`, `tools/`, README | 3.0 |
| 3.2 | Importar do tnsnames, gravar o endereço completo, colar string de conexão | `feature/importar-tnsnames` | Providers (leitor do tnsnames), App (Conexões, editor), DevSeeder | 3.0 |
| 3.3 | Backup completo, restaurar e backup automático | `feature/backup` | Security (formato), Storage (backup online), App (Configurações, assistente) | 3.0 |
| 3.4 | Exportar e importar JSON (com ou sem senhas) e Copiar senha | `feature/exportar-json` | Security, App (Conexões, editor) | 3.2, 3.3 |
| 3.5 | Configurar a IA com um clique e trocar o token | `feature/configurar-ia` | App (Clientes de IA, serviço de configuração) | 3.0 |
| 3.6 | `find_columns` e `get_source` | `feature/colunas-e-codigo` | Providers (metadados), Gateway, Mcp | 3.0 |
| 3.7a | Tela Conexões: busca, filtros, testar pelo cartão e ações em massa | `feature/tela-conexoes` | App (Conexões), Core (busca) | 3.0 |
| 3.7b | Bandeja, Painel e correção do Em uso | `feature/bandeja-e-telas` | App (bandeja, Painel, Em uso), Storage (estatísticas) | 3.4 |
| 3.8 | Consultas salvas | `feature/consultas-salvas` | Storage, Providers (parâmetros), Gateway, Mcp, App (tela nova) | 3.6 |
| 3.9 | Máscara pelo conteúdo | `feature/mascara-conteudo` | Gateway (máscara), App (Permissões) | 3.6 |
| 3.10 | Usuário separado para gravações | `feature/usuario-escrita` | Gateway, Providers (privilégios), editor, formatos | 3.4, 3.8, 3.9 |
| 3.11 | Aprovar parecidas por um tempo | `feature/aprovar-parecidas` | Gateway (aprovação), App (aprovação, notificação, Em uso) | 3.10 |
| 3.12 | Prévia com amostra do antes e depois | `feature/previa-amostra` | Providers, Gateway, App (aprovação) | 3.11 |
| 3.13 | Trava de custo **(0.4)** | `feature/trava-custo` | Providers (estimativa), Gateway, App (Permissões) | 3.12 |
| 3.14 | PostgreSQL | `feature/postgresql` | SqlAnalysis, Providers, editor, formatos | 3.10 |
| 3.15 | MySQL **(0.4)** | `feature/mysql` | SqlAnalysis, Providers, editor, formatos | 3.14 |
| 3.16 | Interface em inglês **(0.4)** | `feature/ingles` | App (todos os `.resw`, Configurações), AGENTS.md, README | 3.2–3.15 |
| 3.17 | winget | `feature/winget` | `installer/winget/`, release.yml | 3.1 |
| 3.19 | Correção: alvo de gravação escondido (SQL Server) | `fix/sqlserver-alvo-gravacao` | SqlAnalysis, GrantScope | 3.14 |
| 4.0 | Console: base e regras | `feature/console-base` | Core (contrato), Gateway (serviço do Console), Storage, App (página, WebView2) | 3.19 |
| 4.1 | Console: editor e execução | `feature/console-editor` | App (Console, recursos web), Providers | 4.0 |
| 4.2 | Console: grade e edição de dados | `feature/console-grade` | App (grade), Gateway (gravação por chave), Providers (metadados) | 4.1 |
| 3.18 | Lançamento 0.3.0 | merge para `main` | — | as da 0.3 |

**Ordem e paralelismo** (cada agente no seu worktree):

1. **3.0** (revisor).
2. **Onda A**, em paralelo: 3.1, 3.2, 3.3, 3.5, 3.6.
3. **Onda B**, em paralelo: 3.4 (depois da 3.2 e da 3.3), 3.8 e 3.9 (depois da 3.6), 3.17 (depois da 3.1).
4. **Onda C**, em paralelo: 3.7b (depois da 3.4) e 3.10 (depois da 3.4, 3.8 e 3.9).
5. **Onda D**, duas filas em paralelo: **3.11 → 3.12 → 3.13** (aprovação) e **3.14 → 3.15** (bancos novos).
6. **3.16** depois de todas as fases com tela (traduz tudo de uma vez).
7. **3.18**.

Conflitos pequenos em `AppServices.cs`, `DevSeeder.cs`, `QueryGateway.cs` e `PLAN.md` o revisor resolve no merge.

---

## 3.0 — Contratos v3 (revisor, depois congelados)

Todas as mudanças de contrato da versão entram de uma vez, com **uma única migração 3**. As implementações
existentes ganham os membros novos lançando `NotSupportedException` até a fase que os implementa; os fakes dos
testes são atualizados.

A 3.0 sai numa release (0.2.1), então **nada novo pode ser alcançado antes da fase dele**: PostgreSQL e MySQL
não aparecem no editor e a importação recusa esses tipos com mensagem clara (nunca uma exceção); nenhuma
ferramenta MCP nova é registrada; toda chave nova de enum entra no `Enums.resw`.

**Conexões e regras**

- `ConnectionProfile.TnsAlias` (`string?`): apelido de origem quando o endereço completo foi gravado em
  `DataSource`; `null` nos outros casos (3.2).
- `ConnectionProfile.WriteUsername` (`string?`) e `EncryptedWritePassword` (`byte[]?`): usuário para gravações
  (3.10). O gateway monta um perfil efetivo com eles; os providers não mudam por causa disso.
- `ConnectionProfile.ExtraOptions` (`string`, padrão `""`): opções extras da string de conexão (`chave=valor;...`),
  validadas pelo builder de cada provider; chaves de usuário e senha recusadas. Serve para modo SSL do
  PostgreSQL, `Encrypt`/`TrustServerCertificate` do SQL Server etc.
- `DatabaseKind.PostgreSql` e `MySql`. As telas só oferecem tipos com provider registrado, então nada aparece
  antes da 3.14/3.15; a análise de SQL devolve erro para dialeto sem suporte.
- `ConnectionRules.MaskedValueKinds` (`SensitiveValueKind`, flags: `None`, `Cpf`, `Cnpj`, `Email`, `Phone`),
  padrão `None` (3.9).
- `ConnectionRules.MaxEstimatedRows` (`long?`, `null` = desligado) e `EstimateFailureAction`
  (`Run` | `AskApproval`, padrão `Run`) (3.13).

**Execução e providers**

- `ExecutionRequest.Parameters` (`IReadOnlyDictionary<string, object?>`, vazio por padrão): parâmetros
  vinculados pelo provider, nunca concatenados (3.8).
- `ExecutionRequest.SampleRows` (`int`, 0 = sem amostra) e `StatementResult.Sample` (`PreviewSample?`);
  `PreviewSample` (`Columns`, `Before`, `After`, `Truncated`) (3.12).
- `IDatabaseProvider.FindColumnsAsync(profile, password, pattern, schema, limit, ct)` →
  `IReadOnlyList<ColumnMatch>` (`Schema`, `Table`, `Column`, `DataType`) (3.6).
- `IDatabaseProvider.GetSourceAsync(profile, password, objectName, ct)` → `ObjectSource?` (`Schema`, `Name`,
  `Type`, `Lines`, `IsEncrypted`) (3.6).
- `IDatabaseProvider.EstimateRowsAsync(profile, password, statement, timeoutSeconds, ct)` → `long?` (3.13).

**Gateway, aprovação e atividade**

- `IQueryGateway.FindColumnsAsync(client, connection, pattern, schema, ct)`,
  `GetSourceAsync(client, connection, objectName, startLine, maxLines, ct)`,
  `ListSavedQueriesAsync(client, connection, ct)` e `RunSavedQueryAsync(client, name, parameters, ct)`.
- `BlockReason.SavedQueryInvalid` (consulta inexistente, parâmetro faltando ou de tipo errado) + chave no `Enums.resw`.
- `ApprovalRequest.EstimatedRows` (`long?`) e `ApprovalRequest.Sample` (`PreviewSample?`).
- `ApprovalGrant` (`Id`, `ClientId`, `ConnectionName`, `Operations`, `Objects`, `ExpiresAt`) e no
  `IApprovalBroker`: `Resolve(requestId, approved, grantFor)`, `Grants`, `FindGrant(request)`, `Revoke(id)`,
  `RevokeAll()`, evento `GrantsChanged` (3.11).
- `RunningQuery.State` (`RunningQueryState { Running, AwaitingApproval }`) e
  `IActivityMonitor.SetState(queryId, state)`: o gateway marca `AwaitingApproval` durante a espera da prévia.
- `HistoryEntry.EstimatedRows` (`long?`) e `HistoryEntry.ViaGrant` (`bool`).
- `HistoryStats.SlowestToday` (5 pedidos mais lentos) e `BlockedByClient` (contagem por cliente, hoje) (3.7b).

**Consultas salvas** (3.8)

- `SavedQuery` (`Id`, `Name`, `Description`, `ConnectionId`, `Sql`, `Parameters`, `SkipApproval`,
  `ApprovedSqlHash`, `CreatedAt`, `UpdatedAt`) e `SavedQueryParameter` (`Name`, `Type`: `Text` | `Number` |
  `Date`, `Required`, `DefaultValue`).
- `ISavedQueryRepository` (`List`, `Get(name)`, `Save`, `Delete`). O SQL fica cifrado pelo cofre, como no histórico.

**Clientes, cofre e eventos**

- `AiClient.ConfigTargets` (`IReadOnlyList<ClientConfigTarget>`): arquivos que o Doorman gravou para o cliente.
  `ClientConfigTarget(Tool, FilePath, WrittenAt)` (3.5).
- `IVault.VerifyMasterPassword(string)` → `bool`: confere sem mudar o estado; `false` sem senha mestra (3.4).
- `AppEventType`: `PlaintextExported`, `PasswordCopied`, `ClientConfigWritten`, `AutoBackupFailed`,
  `SavedQueryChanged`, `GrantCreated`, `GrantRevoked` (+ chaves no `Enums.resw`). Backup completo e
  restauração usam os `BackupExported`/`BackupImported` existentes, com o tipo no `Subject`.

**Configurações** (`AppSettings`, no JSON, sem coluna)

- `AutoBackupEnabled` (`false`), `AutoBackupFolder` (`string?`), `AutoBackupKeep` (`7`), `LastAutoBackupAt`.
- `GrantMinutes` (`10`).
- `Language` (`AppLanguage { System, Portuguese, English }`).

**Arquivos** (`Packages.cs`)

- `FullBackup` (conexões com senha só em memória, clientes, consultas salvas, configurações),
  `IBackupService` (`Create(backup, filePassword)` / `Read(content, filePassword)`) e `IJsonExportService`
  (`Export(data, includePasswords)` / `Read(content)`).

**Migração 3 (SQLite)**

```sql
ALTER TABLE connections ADD COLUMN tns_alias TEXT NULL;
ALTER TABLE connections ADD COLUMN write_username TEXT NULL;
ALTER TABLE connections ADD COLUMN write_password BLOB NULL;
ALTER TABLE connections ADD COLUMN extra_options TEXT NOT NULL DEFAULT '';
ALTER TABLE ai_clients ADD COLUMN config_targets TEXT NOT NULL DEFAULT '[]';
ALTER TABLE history ADD COLUMN estimated_rows INTEGER NULL;
ALTER TABLE history ADD COLUMN via_grant INTEGER NOT NULL DEFAULT 0;
CREATE TABLE saved_queries (
    id TEXT PRIMARY KEY,
    name TEXT NOT NULL UNIQUE COLLATE NOCASE,
    description TEXT NOT NULL DEFAULT '',
    connection_id TEXT NOT NULL,
    encrypted_sql BLOB NOT NULL,
    parameters TEXT NOT NULL DEFAULT '[]',
    skip_approval INTEGER NOT NULL DEFAULT 0,
    approved_sql_hash BLOB NULL,
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL
);
```

Os repositórios leem e gravam os campos novos; apagar uma conexão apaga as consultas salvas dela. Teste: banco
na versão 2 sobe para 3 sem perder dados. O teste de deriva entra aqui cobrindo o `.doorman`; a 3.3 e a 3.4
acrescentam os formatos delas.

Commit: `Contratos v3 e migração 3`.

---

## 3.1 — Release no merge para `main` e proteção da `main`

**`release.yml`**

- Dispara em **push na `main`** (e `workflow_dispatch`, que continua gerando só o artefato). Sai o gatilho de tag.
- **Guarda**, antes de tudo (script em `tools/`, para poder rodar localmente também):
  - o commit da `main` precisa ser um **merge com dois pais**, o segundo pai contido em `origin/development`, e a
    árvore igual à do segundo pai (`git diff --quiet HEAD^2 HEAD`);
  - senão: falha com "main só recebe merge da development" e **não lança nada**.
- Versão: lida do `Directory.Build.props` (3 números). Tag `v<versão>` já existe → falha com "versão já lançada:
  suba a versão na development".
- Testes, MSI e `gh release create v<versão> --target <commit do merge> --generate-notes`: o próprio workflow
  cria a tag (tag criada pelo token do workflow não dispara outros workflows).
- Merge pelo GitHub: só "Create a merge commit"; squash e rebase não passam na guarda.

**Proteção local**: `.githooks/pre-commit` recusa commit com a `main` ativa (o merge sem conflito não passa por
esse hook). Cada clone liga uma vez com `git config core.hooksPath .githooks` (README e AGENTS.md). Nunca usar
`--no-verify`.

**No GitHub (dono)**: regra na `main` bloqueando force push e exclusão; se o merge for por PR, exigir PR e
permitir só merge commit.

**Verificação**: não dá para rodar o workflow sem push. `actions/checkout` com `fetch-depth: 0` (a guarda
precisa de `origin/development`). Testar o script da guarda num repositório temporário (merge certo, commit
direto na `main`, merge de outra branch, versão repetida) e relatar. Se a guarda falhar no merge real, corrigir
no PR seguinte; nunca com push direto na `main`.

Commit: `Release automática no merge para main`.

---

## 3.2 — Importar do tnsnames e não depender dele

**Leitor do tnsnames** (`Doorman.Providers`, evolui o `TnsLocator`): entradas com todos os apelidos
(`A, B = (...)`), descritor em uma linha, host(s), porta e `SERVICE_NAME`/`SID`; comentários `#`; `IFILE`
relativo à pasta do arquivo, com proteção contra ciclo e limite de profundidade; vários `ADDRESS` (mostra o
primeiro e "+N"). Pastas procuradas: as de hoje, ou só a de `--tns-root`.

**Importar**: Conexões → Importar vira menu (`.doorman`, **tnsnames.ora**, e JSON na 3.4). O diálogo lista os
apelidos de todos os arquivos achados, com host/porta/serviço e a pasta de origem, e marca os já cadastrados
(`DataSource` ou `TnsAlias` iguais). Escolha múltipla, ambiente (padrão Desenvolvimento) e a opção **Gravar o
endereço completo**. Cria conexões Oracle **desativadas**, sem senha; ao final, diz para informar a senha
(ou ligar a wallet) em cada uma.

**Não depender do arquivo** (editor de conexão Oracle):

- Com `DataSource` = apelido encontrado: botão **Gravar endereço completo** → `DataSource` = descritor,
  `TnsAlias` = apelido.
- Com `TnsAlias` preenchido: linha "Copiado de `<apelido>`" com **Atualizar do tnsnames** e **Voltar ao apelido**.
- Com wallet: botão desligado, com o motivo (a wallet é achada pela pasta do tnsnames).

**Colar string de conexão** (editor): EZConnect (`host[:porta]/serviço`), descritor `(DESCRIPTION=...)`,
ADO.NET (`Data Source`, `User Id`, `Password`, `Initial Catalog`, `Integrated Security`), JDBC Oracle
(`@//host:porta/serviço`, `@host:porta:SID`, `@(DESCRIPTION...)`) e JDBC SQL Server. Detecta o tipo e
preenche o formulário; a senha, se vier, vai direto para a caixa de senha (nunca aparece, nunca vai para log).
Opções que não têm campo próprio vão para `ExtraOptions`.

**Dev**: `--tns-root`; `tests/fixtures/tnsnames/` com arquivos fictícios (multi-apelido, IFILE, comentários,
vários endereços, arquivo quebrado).

**Testes**: leitor (cada caso das fixtures), importação cria desativadas e não duplica, gravar/atualizar/voltar,
cada formato de string colada, senha colada nunca exposta no VM.

Commit: `Importação do tnsnames e string de conexão`.

## 3.3 — Backup completo, restaurar e backup automático

**Backup completo** (Configurações → Backup → **Fazer backup completo**): arquivo `.doorman` com
`format: "doorman-backup"`, `version: 1`, **sempre** protegido por senha do arquivo (digitada duas vezes;
mesma derivação e cifra do `.doorman` de hoje). Conteúdo: todas as conexões (com senhas, inclusive a de
gravação), clientes de IA (nome, tipo, hash e prefixo do token, conexões permitidas, somente leitura, ativo),
consultas salvas e configurações. `ConfigTargets` e histórico não vão (são da máquina). Como o token só existe
como hash, **as IAs continuam funcionando com os mesmos tokens** depois de restaurar.

**Restaurar**:

- No assistente da primeira execução: **Criar cofre novo** ou **Restaurar de um backup** (cofre vazio).
- Em Configurações: **Substituir tudo por um backup**, com confirmação digitada; apaga conexões, clientes,
  consultas salvas e configurações atuais.
- Senhas e SQL das consultas são cifrados de novo com a chave do cofre atual. Conexões voltam **desativadas**.

**Backup automático** (Configurações → Backup): ligar, pasta, quantos guardar (padrão 7). Uma vez por dia
(ao abrir e por timer), cópia consistente pela **API de backup online do SQLite** (o banco está em WAL;
nunca copiar o arquivo) para `doorman-AAAAMMDD-HHmm.db`; apaga os mais antigos desse padrão naquela pasta.
Falha → `AutoBackupFailed` + InfoBar. Texto na tela: a cópia abre com a senha mestra; sem senha mestra, só
neste usuário do Windows. README: como voltar uma cópia (fechar o Doorman e trocar o `doorman.db`).

**Testes**: ida e volta com deriva por reflexão, senha errada, arquivo adulterado, restaurar recifra e mantém
os hashes, retenção apaga só o padrão certo, backup com dados ainda no WAL.

Commit: `Backup completo, restauração e backup automático`.

## 3.4 — JSON e Copiar senha

**Exportar JSON** (Conexões → Exportar → **JSON**): `format: "doorman-json"`, `version: 1`, indentado.
Conexões escolhidas (ou todas), com regras, permissões, instruções e consultas salvas; opcionalmente clientes
(sem token nem hash) e configurações. Sem senhas por padrão: a chave `password` **não existe** no arquivo.

**Incluir senhas em texto aberto** (caixa desligada por padrão):

- Só pela interface. Nenhuma ferramenta MCP, flag ou argumento faz isso.
- Aviso vermelho: qualquer programa no seu usuário do Windows, inclusive uma IA, consegue ler o arquivo.
- Pede a **senha mestra de novo** (`VerifyMasterPassword`). Sem senha mestra: confirmação digitada, e a tela
  diz que essa trava é fraca.
- Registra `PlaintextExported` (quantas conexões e o nome do arquivo).
- Não prometer que permissões de arquivo protegem contra programas do mesmo usuário.

**Importar JSON** (Conexões → Importar → **JSON**): cria as conexões desativadas, com as consultas salvas
delas; senhas presentes são cifradas na hora. Clientes e configurações do arquivo são ignorados (clientes
precisam de token novo).

**Copiar senha** (menu "…" da conexão; não aparece com wallet ou autenticação do Windows): pede a senha mestra
(sem ela, confirmação simples); copia com `IsAllowedInHistory = false` e `IsRoamable = false`; depois de
30 s, limpa a área de transferência **só se ainda tiver o mesmo conteúdo**; registra `PasswordCopied`.

**Testes**: deriva por reflexão no JSON; sem senhas → nenhuma chave `password`; importar com e sem senha;
senha mestra errada bloqueia; área de transferência por uma abstração testável.

Commit: `Exportação em JSON e cópia de senha`.

## 3.5 — Configurar a IA com um clique

Clientes de IA → depois de criar o cliente (ou no menu "…"): **Configurar automaticamente**, com a lista das
ferramentas detectadas:

| Ferramenta | Como |
|---|---|
| Claude Code | CLI `claude mcp add` quando estiver no PATH; senão, o `~\.claude.json` |
| Claude Desktop | `claude_desktop_config.json` (instalação comum e a do pacote da loja), pela `Doorman.Bridge.exe` |
| Cursor | `~\.cursor\mcp.json` |
| VS Code | `mcp.json` do usuário |
| Codex CLI | `~\.codex\config.toml` |
| Gemini CLI | `~\.gemini\settings.json` |

Os caminhos mudam entre versões das ferramentas: confirmar os atuais na fase e manter a configuração para
copiar como alternativa.

- Antes de gravar: mostra a diferença (só a entrada `doorman`) e faz cópia do arquivo
  (`<arquivo>.doorman-bak-<data>`). Arquivo inválido → não grava e explica.
- Atualiza **todas** as entradas `doorman` do arquivo (escopo de usuário e de cada projeto), nunca outras
  entradas, preservando o resto do arquivo.
- Guarda o destino em `ConfigTargets` e registra `ClientConfigWritten`.
- **Trocar token** (já existe: `ClientTokenRegenerated`) passa a oferecer **Atualizar as configurações** dos
  destinos gravados.
- Com `--client-config-root`: tudo dentro da pasta falsa e nenhum CLI chamado.
- Biblioteca de TOML, se precisar: avisar o revisor antes de adicionar.

**Testes**: pastas temporárias; mescla preserva outros servidores; vários escopos atualizados; cópia criada;
arquivo quebrado não é tocado; troca de token reescreve só os destinos guardados.

Commit: `Configuração automática das IAs`.

## 3.6 — `find_columns` e `get_source`

- `find_columns(connection, pattern, schema?)` (somente leitura): nome de coluna com `LIKE`, padrão de no
  mínimo 3 caracteres fora os `%`, até 200 resultados com `truncated`. Oracle `ALL_TAB_COLUMNS`; SQL Server
  `sys.columns`.
- `get_source(connection, object, startLine?, maxLines?)`: views, procedures, functions, packages (spec e
  body), triggers; 400 linhas por chamada com `totalLines`. Oracle `ALL_SOURCE` e `ALL_VIEWS.TEXT` (LONG: usar
  `InitialLONGFetchSize = -1`); SQL Server `sys.sql_modules`, que devolve NULL para módulo cifrado → mensagem clara.
- Gateway: mesmo caminho do `list_tables`; **`AllowedSchemas` e `BlockedTables` filtram os resultados** do
  `find_columns` e barram o objeto do `get_source`; histórico com o nome da ferramenta.
- Descrições das ferramentas em inglês, como as atuais.

**Testes**: gateway com fake (filtros, limites, padrão curto, bloqueados); SQL gerado no Oracle; LocalDB
(view, procedure, módulo cifrado, busca de colunas).

Commit: `Busca de colunas e código-fonte de objetos`.

## 3.7a — Tela Conexões: busca, teste e ações em massa

Pedido do dono (11/12): pesquisar, testar sem abrir a configuração e agir em várias conexões de uma vez.

- **Busca** no topo: nome, descrição e endereço (servidor, serviço, fonte de dados, alias TNS), sem diferenciar
  maiúsculas nem acentos. **Filtros** de ambiente, tipo e estado (ativas/inativas). Mostra "N de M" e uma
  mensagem quando nada bate. A regra de busca fica no Core (pura, com testes).
- **Testar pelo cartão**: item **Testar conexão** no menu "…", com o mesmo `ConnectionChecker` do editor e a
  senha guardada. O resultado fica no cartão (conectou em N ms, ou a falha resumida com o detalhe na dica)
  até a próxima mudança da conexão.
- **Modo de seleção**: botão **Selecionar** põe uma caixa em cada cartão; **Selecionar tudo** marca só o que o
  filtro mostra; contador de selecionadas; **Esc** ou **Cancelar** sai. Ações:
  - **Testar** (no máximo 4 ao mesmo tempo, resultado em cada cartão; sair da tela cancela);
  - **Ativar por ▸** (1 h, 4 h, até o fim do dia, até desligar) e **Desativar**;
  - **Exportar** (abre a exportação só com as selecionadas marcadas);
  - **Excluir** (uma confirmação com os nomes; as de produção em destaque). Cada exclusão segue o mesmo
    caminho da exclusão de uma conexão (eventos, consultas salvas).
- Nada muda no Storage nem no MCP.

**Testes**: regra de busca (acentos, maiúsculas, campos, filtros combinados) no Core; exportação com
pré-seleção; prints da tela em lista, filtrada, em seleção e com resultado de teste.

Commit: `Tela Conexões com busca, teste e ações em massa`.

## 3.7b — Bandeja, Painel e Em uso

- **Bandeja**: menu **Conexões ▸** com cada conexão → Ativar 1 h / 4 h / até o fim do dia / Desativar;
  **Pausar tudo** / **Retomar**; **Abrir**; **Sair**. Cofre bloqueado: itens desligados e **Desbloquear**.
- **Painel**: "Mais lentas hoje" e "Bloqueios por cliente".
- **Em uso**: pedido em `AwaitingApproval` aparece só como aprovação pendente.

**Testes**: consultas de estatística no Storage; estado no monitor de atividade.

Commit: `Bandeja com conexões e melhorias do Painel e do Em uso`.

## 3.8 — Consultas salvas

- Tela **Consultas salvas** (item novo no menu): nome (identificador), descrição, conexão, SQL com parâmetros
  nomeados, tipo e padrão de cada parâmetro, **Dispensar aprovação**.
- MCP: `list_saved_queries(connection?)` e `run_saved_query(name, parameters)`. **Nenhuma** ferramenta cria ou
  edita consulta salva.
- Parâmetros sempre **vinculados** (`ExecutionRequest.Parameters`), nunca concatenados. A consulta é analisada
  de novo a cada execução.
- Permissões da conexão e cliente somente leitura continuam valendo. **Dispensar aprovação** guarda o hash do
  SQL; mudou o SQL → a dispensa deixa de valer até ser ligada de novo.
- Registra `SavedQueryChanged`.

**Testes**: vinculação nos dois providers (LocalDB para o SQL Server), parâmetro faltando ou de tipo errado,
dispensa invalidada pela mudança do SQL, cliente somente leitura com consulta de escrita.

Commit: `Consultas salvas para a IA`.

## 3.9 — Máscara pelo conteúdo

- Permissões → **Mascarar pelo conteúdo**: CPF, CNPJ, e-mail, telefone. Padrão ligado em conexões novas de
  Produção.
- CPF e CNPJ conferidos pelos dígitos verificadores (menos falso positivo); valores numéricos completados com
  zeros à esquerda antes de conferir (CPF guardado como número perde os zeros).
- Vale em todo resultado que vai para a IA: `run_query`, consultas salvas e a amostra da prévia (3.12).

**Testes**: cada tipo, com e sem formatação; números sem zeros à esquerda; falsos positivos comuns (datas,
códigos de 11 dígitos inválidos).

Commit: `Máscara de dados sensíveis pelo conteúdo`.

## 3.10 — Usuário separado para gravações

- Editor: **Usuário para gravar** (opcional, usuário e senha). Leituras sempre pelo usuário principal;
  gravações pelo de escrita, só quando permitidas e aprovadas; a prévia (3e da 0.2) usa o de escrita.
- **Verificar privilégios** confere os dois e avisa se o de leitura consegue gravar.
- `.doorman`, backup e JSON levam os campos novos; **Copiar senha** oferece as duas.

**Testes**: gateway escolhe o usuário certo em cada caminho (leitura, gravação, prévia, consulta salva);
formatos com deriva.

Commit: `Usuário separado para gravações`.

## 3.11 — Aprovar parecidas por um tempo

- Aprovação (janela, notificação e Em uso): **Aprovar e liberar parecidas por 10 min** (`GrantMinutes`).
- "Parecida" = mesmo cliente, mesma conexão, mesmos tipos de operação e mesmos objetos
  (`ReferencedObjects`, que é aproximado). Uma liberação de UPDATE nunca cobre DELETE.
- Limite de linhas alteradas continua valendo. Liberações aparecem no Em uso com **Revogar** e acabam ao
  bloquear, pausar ou fechar o Doorman. O histórico marca `ViaGrant`; eventos `GrantCreated`/`GrantRevoked`.

**Testes**: casa e não casa (outro objeto, outra operação, outro cliente), expiração com relógio falso,
revogação, limpeza ao bloquear e pausar.

Commit: `Liberação temporária de pedidos parecidos`.

## 3.12 — Prévia com amostra

- Com a prévia ligada, a aprovação mostra até 5 linhas antes e depois, com a máscara aplicada.
- SQL Server: `OUTPUT deleted.*, inserted.*`; em tabela com trigger ativa o `OUTPUT` sem `INTO` falha →
  volta para só a contagem.
- Oracle: só UPDATE/DELETE de uma tabela; lê os `ROWID` das linhas-alvo antes e relê depois.
- INSERT e MERGE: só a contagem.

**Testes**: LocalDB (UPDATE, DELETE, tabela com trigger), geração do SQL do Oracle, máscara na amostra.

Commit: `Amostra das linhas na prévia da aprovação`.

## 3.13 — Trava de custo

- Permissões → **Pedir aprovação acima de N linhas estimadas** (desligado por padrão). Vale para pedidos de
  IA só de leitura (`run_query`, `execute_sql` e consultas salvas); lote com gravação segue como antes.
- Usar **linhas estimadas**, não custo (as unidades de custo mudam entre bancos). Oracle: cardinalidade da
  linha 0 do plano (mesma mecânica do `explain_query`, com rollback); SQL Server: `SHOWPLAN_XML`.
- Se a estimativa falhar (sem permissão, por exemplo): **Rodar mesmo assim** (padrão) ou **Pedir aprovação**.
  Acima do limite sempre pergunta. O histórico guarda a estimativa; a aprovação mostra "Estimativa: N linhas" ou, quando
  pergunta só por isso, que a estimativa falhou (`ApprovalRequest.EstimateFailed`).
- Consulta salva com parâmetros no PostgreSQL fica sem estimativa e segue a regra de falha.

**Testes**: gateway com estimativas falsas (abaixo, acima, falha em cada modo); LocalDB para o `SHOWPLAN_XML`.

Commit: `Aprovação para consultas com muitas linhas estimadas`.

## 3.14 — PostgreSQL

- Npgsql. **Análise de SQL** (o núcleo de segurança): strings com `$$`/`$tag$` e `E''`, `::`, identificadores
  com aspas; `DO` e funções = código; `COPY` e `SET ROLE`/`SET SESSION AUTHORIZATION` bloqueados;
  `FOR UPDATE/SHARE` = trava; `SELECT INTO` cria tabela; `dblink`/FDW = outro banco.
- Leitura: `SET TRANSACTION READ ONLY`. Plano: `EXPLAIN (FORMAT TEXT)`. Metadados por `information_schema` e
  `pg_catalog`; código por `pg_get_viewdef`/`pg_get_functiondef`; estimativa pelo plano; amostra lida antes com o
  WHERE e relida pela chave primária depois (`PostgreSqlWriteSampler`, leituras em savepoint).
- Editor: host, porta, banco; SSL por `ExtraOptions`. Formatos e colar string (URI `postgresql://`).
- Testes de integração pulados sem servidor; na CI, verificar se a imagem Windows tem PostgreSQL instalado e
  subir o serviço, senão pular.
- `AGENTS.md` e README: bancos suportados.

Commit: `Suporte a PostgreSQL`.

## 3.15 — MySQL

- MySqlConnector. **Análise de SQL**: crases, comentário `#`, e **`/*! ... */` é código executável** (analisar o
  conteúdo ou bloquear); `DELIMITER` rejeitado; `LOAD DATA`, `SELECT ... INTO OUTFILE/DUMPFILE` e `HANDLER`
  bloqueados; `LOCK TABLES` e `FOR UPDATE`/`LOCK IN SHARE MODE` = trava.
- Leitura: `START TRANSACTION READ ONLY`. Plano: `EXPLAIN FORMAT=TREE` (com `EXPLAIN` simples de reserva).
  Metadados por `information_schema`; código por `SHOW CREATE`. Amostra: só a contagem. Anotar diferenças do
  MariaDB.
- Formatos e colar string (URI `mysql://`). Testes como na 3.14.

Commit: `Suporte a MySQL`.

## 3.16 — Interface em inglês

- **Antes de traduzir**: provar como trocar o idioma num app WinUI sem pacote (sobreposição do idioma do
  MRT Core). Se não der, segue o idioma do Windows, sem opção na tela.
- `Strings/en-US/*.resw` para todos os arquivos (inclusive os das fases 3.2–3.15); teste de paridade de chaves
  entre pt-BR e en-US.
- Configurações → **Idioma** (Automático / Português / English), com reinício.
- `AGENTS.md`: a regra de idioma passa a exigir o texto nos dois `.resw`. README em inglês conforme a decisão
  pendente. Prints das telas nos dois idiomas.

Commit: `Interface em inglês`.

## 3.17 — winget

- `tools/new-winget-manifests.ps1` gera os manifestos (identificador `mrcsmcl.Doorman`, MSI por usuário,
  localidades en-US e pt-BR); `tools/test-winget-manifests.ps1` confere o formato e roda `winget validate`.
- Passo no `release.yml`, depois da release, que gera os manifestos da versão (URL, SHA-256 e ProductCode
  reais) e os anexa à execução como artefato. **Sem token e sem envio automático**: a PR no
  `microsoft/winget-pkgs` é do dono.

Commit: `Manifesto do winget`.

## Release de cada fase (0.2.X)

1. A fase entra na `development` (merge `--no-ff` depois da revisão).
2. Build sem avisos (também com `-p:LangVersion=14`), todos os testes, nenhum pacote vulnerável.
3. Commit `Versão 0.2.X` no `Directory.Build.props`; push da `development`; PR para `main`.
4. Depois do merge: conferir que a release saiu com o MSI e o `.sha256`.

**0.2.1 (fases 3.0 e 3.1)** é a primeira atualização automática real e roda a migração 3 no cofre do dono.
Antes do PR: subir para a versão 3 uma pasta de dados criada pelo build 0.2.0 (`--dev-seed`), ver o que a 0.2.0
faz ao abrir um banco na versão 3 (caminho de volta) e avisar o dono para copiar os `doorman.db*` antes de
atualizar.

## 3.18 — Fechamento 0.3.0

A última fase a entrar (normalmente a 3.16) sai como **0.3.0**, com a revisão completa:

1. Build sem avisos (também com `-p:LangVersion=14`); todos os testes; prints de todas as telas nos dois temas
   e nos dois idiomas; `dotnet list package --vulnerable --include-transitive` vazio.
2. `Version` 0.3.0 no `Directory.Build.props` (commit na `development`).
3. PR `development` → `main`; no merge, o workflow confere a guarda, cria a tag `v0.3.0` e a release.

Na 0.3.0 os prints são só no idioma pt-BR (o inglês é da 0.4).

**O dono testa**: importar do tnsnames real; configurar o Claude Code real; backup e restauração do cofre real;
exportação com senhas; bandeja; consultas salvas, máscara, usuário de escrita e amostra no Oracle; PostgreSQL
real; Console (consulta, edição e gravação numa base de desenvolvimento); winget.

---

## 3.19 — Correção: alvo de gravação escondido (SQL Server)

No SQL Server, `INSERT B ...` sem `INTO` e as formas com `TOP` (`UPDATE TOP (n) X ... FROM B`,
`DELETE TOP (n) X FROM B`) não listavam a tabela gravada nos objetos citados, então tabelas bloqueadas e
esquemas permitidos não barravam essas gravações. Todas as formas de alvo (INSERT, UPDATE, DELETE, MERGE, com
alias, CTE, hints, `OUTPUT ... INTO`) passam a listar a tabela real; quando o alvo não dá para saber com
certeza, a instrução recebe o tratamento mais restritivo. Oracle e PostgreSQL conferidos pela mesma classe de
problema. A regra das liberações (3.11) continua valendo: UPDATE/DELETE com um único objeto cita a tabela gravada.

Commit: `Tabela gravada sempre entre os objetos citados`.

---

# Console SQL (0.3: 4.0–4.2; 0.4: 4.3–4.7)

Uma página **Console** no Doorman, no estilo de SSMS/DBeaver: o dono escolhe a conexão, escreve SQL, roda, vê o
resultado numa grade, edita e grava. Na 0.4 ganha transações manuais, autocomplete e um assistente de IA
configurável (revisar, gerar e completar enquanto digita).

## Decisões do Console

| Tema | Decisão |
|---|---|
| Quem usa | Só o dono, na interface. O Console **não** é exposto por MCP e não muda nada do caminho das IAs. |
| Regras | O Console **não** segue as permissões dadas às IAs (a senha é do dono), mas tem proteções próprias: gravação em conexão de **produção** pede confirmação mostrando o SQL; gravações usam o usuário de gravação (3.10) quando houver; o cofre precisa estar desbloqueado (a pausa das IAs não afeta o Console). |
| Histórico | Tudo que o Console roda entra no Histórico como cliente **"Você (Console)"**, sem valores, como o resto. |
| Máscara | Colunas mascaradas aparecem mascaradas também no Console; **Revelar** (por coluna, na aba) pede confirmação e fica no Histórico. Coluna mascarada não é editável enquanto não for revelada. *(Padrão adotado; o dono pode trocar.)* |
| Editor | **Monaco** (o editor do VS Code, licença MIT) num **WebView2**, empacotado no MSI, sem internet: pasta local mapeada por `SetVirtualHostNameToFolderMapping`, CSP sem rede, dados do WebView2 dentro da pasta de dados do Doorman. Barra, abas e seletor de conexão continuam WinUI. |
| Grade | Na mesma página web, com rolagem virtual (100 mil linhas sem travar), seleção, cópia e edição por célula. Sem framework pesado; dependência nova só MIT e listada nos avisos de terceiros. |
| Ponte | Mensagens JSON tipadas entre C# e a página (`postMessage`), validadas dos dois lados. A página nunca recebe senha nem token e não acessa nada fora da ponte. |
| Assistente (0.4) | Provedores **Anthropic** e **compatível com OpenAI** (cobre OpenAI, Azure, Ollama, LM Studio). Chave da API no cofre. Padrão: Claude Sonnet 5.5 para revisar e gerar; Claude Haiku 5.5 para a sugestão enquanto digita. *(Padrão adotado; o dono pode trocar.)* |

## 4.0 — Console: base e regras

- **Contrato** (revisor, commit próprio): origem da execução (`Ai` / `Console`) no histórico; configurações do
  Console (limite de linhas, tempo máximo); migração se precisar guardar abas.
- **`ConsoleService`** no Gateway: resolve a conexão e a senha no cofre, roda pelo provedor (leituras com o
  usuário principal em transação somente leitura quando o pedido é só leitura; gravações numa transação, com o
  usuário de gravação se houver), classifica com o analisador para saber se grava, aplica a máscara e registra
  no Histórico. Gravação em produção chama um confirmador injetado (a interface mostra o SQL).
- **Página Console** vazia de conteúdo mas funcional: item no menu lateral, seletor de conexão com o selo de
  ambiente (faixa vermelha em produção), WebView2 carregando uma página local de teste pela ponte.
- **Testes**: serviço com provedores falsos (leitura, gravação, produção confirmada e negada, cofre bloqueado,
  histórico sem valores, máscara); ponte (mensagem inválida recusada).

Commit: `Console: base e regras`.

## 4.1 — Console: editor e execução

- Monaco empacotado (só o necessário para SQL), tema claro/escuro seguindo o app, realce por dialeto
  (Oracle, SQL Server, PostgreSQL).
- **Abas** com arquivos `.sql` (Novo, Abrir, Salvar, Salvar como), reabertas ao voltar ao Console; aviso de
  alteração não salva.
- **Rodar**: F5 roda tudo; Ctrl+Enter roda a instrução do cursor ou a seleção; **Cancelar** de verdade
  (cancela o comando no banco).
- **Resultado**: um conjunto por instrução; aba **Mensagens** (tempo, linhas afetadas, erros do banco com a
  linha marcada no editor); aba **Plano** (o `explain` que já existe).
- **Parâmetros** `:nome`/`@nome` (o leitor das consultas salvas): uma caixa pede os valores; sempre ligados,
  nunca concatenados.
- Limite de linhas (padrão 1.000) com **Buscar mais**; exportar CSV e JSON; copiar como texto.
- **Consultas salvas**: "Abrir no Console" e "Salvar como consulta". Formatar SQL.
- **Testes**: divisão em instruções e "instrução do cursor" por dialeto; parâmetros; cancelamento; LocalDB
  ponta a ponta.

Commit: `Console: editor e execução`.

## 4.2 — Console: grade e edição de dados

- Edição só quando o resultado vem de **uma tabela** (um objeto, sem JOIN, GROUP BY, DISTINCT, UNION ou
  agregação), a **chave primária inteira** está nas colunas e a conexão permite. Senão a grade é somente
  leitura e diz por quê.
- Editar célula, **incluir** e **excluir** linha deixam alterações pendentes marcadas. **Revisar e salvar** mostra
  o SQL gerado (`UPDATE/INSERT/DELETE ... WHERE <chave> = <parâmetro>`), com nomes citados pelo dialeto e
  valores sempre como parâmetros.
- Gravação numa transação; cada comando precisa afetar **exatamente 1 linha** — senão desfaz tudo e aponta a
  linha. Em produção, a confirmação da 4.0.
- Tipos que não se edita pela grade: LOB/binário, calculadas, `rowversion`; identidade fica para o banco no INSERT.
- NULL explícito, datas e números no formato pt-BR, validação de tipo antes de gravar.
- "Copiar como INSERT".
- **Testes**: geração do SQL por dialeto (chave composta, aspas, NULL, tipos); recusa nos casos sem chave ou com
  JOIN; LocalDB: UPDATE/INSERT/DELETE, linha alterada por outro antes de salvar (0 linhas → desfaz).

Commit: `Console: grade e edição de dados`.

## 4.3 — Transações manuais (0.4)

Modo **Automático** (cada execução grava) ou **Manual** (Commit/Rollback na barra, como no SSMS). Aviso de
transação aberta há muito tempo; ao trocar de conexão, bloquear o cofre ou fechar o app com transação aberta:
pergunta, e na falta de resposta faz Rollback.

## 4.4 — Autocomplete (0.4)

Cache por conexão de tabelas, colunas, views e procedures (metadados que o Doorman já lê), atualizado em segundo
plano, com **Recarregar**. Sugestão pelo contexto: tabelas depois de `FROM`/`JOIN`, colunas por alias,
`JOIN ... ON` pelas chaves estrangeiras, palavras-chave e funções do dialeto, trechos (`sel`, `upd`). O
analisador sublinha erro de sintaxe e tabela inexistente.

## 4.5 — Assistente de IA: configuração (0.4)

Configurações → **Assistente**: provedor, endereço (compatível com OpenAI), modelo principal e modelo rápido,
chave no cofre. **O que vai para a IA**: por padrão só o SQL, o dialeto e a estrutura das tabelas citadas;
amostra de resultados só se ligada (desligada por padrão, respeita a máscara); por conexão, "Assistente
permitido" (ligado em DEV, desligado em produção). Limite de chamadas por dia e contador. O Histórico registra
provedor, modelo, tamanho e custo estimado — nunca o conteúdo.

## 4.6 — Revisar, Gerar, Corrigir e Explicar (0.4)

**Revisar**: problemas sublinhados no editor (UPDATE sem WHERE, JOIN que multiplica linhas, comparação com
NULL, filtro sem índice) e **Aplicar** mostra a diferença antes de trocar. **Gerar** (Ctrl+K): descrição em
português → SQL como diferença para aceitar. **Corrigir com IA** quando a execução falha (leva a mensagem do
banco). **Explicar** o SQL ou o plano. Nada roda sozinho.

## 4.7 — Sugestão enquanto digita (0.4)

Texto cinza depois de ~300 ms de pausa (inline completions do Monaco); Tab aceita, Esc descarta, continuar
digitando cancela o pedido. Contexto: texto em volta do cursor e resumo do esquema. Atalho liga/desliga;
indicador na barra.

---

## Revisão de cada fase (checklist do revisor)

- `dotnet build` do App sem erros **e sem avisos** (também com `-p:LangVersion=14`); todos os projetos de
  teste passando; nenhum pacote vulnerável.
- Regras do `AGENTS.md`: textos no `.resw`, curtos; nada de nomes internos; diálogos por `ShowThemedAsync`.
- Telas: print nos temas claro e escuro, alinhamento e textos sem corte; prints só com dados fictícios.
- Segurança: nenhum log de SQL, senha, token ou resultado; nenhum caminho novo que pule o gateway; o agente
  não tocou em tnsnames nem em configuração de IA reais.
- Formatos: teste de deriva passando.
- Commit com a mensagem da fase, sem corpo e sem coautor; merge `--no-ff` em `development`. Nada na `main`
  fora o merge do lançamento.
