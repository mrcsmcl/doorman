# Doorman — Plano

> Documento de referência do projeto. Vale para quem programa (pessoas ou agentes):
> **código, identificadores e comentários em inglês; textos da interface em pt-BR**, sempre em
> arquivos `.resw`, nunca escritos direto no XAML ou no C#.

## 1. Objetivo

O Doorman é um aplicativo de Windows que guarda credenciais de bancos Oracle, SQL Server, PostgreSQL e MySQL e deixa
**qualquer IA compatível com MCP** consultar (e, se você liberar, alterar) esses bancos **sem nunca
receber a credencial**. A IA só enxerga ferramentas (`list_connections`, `run_query`...). Quem abre
a conexão é o Doorman, que aplica as regras, pede sua aprovação quando configurado e registra tudo.

## 2. Decisões já tomadas

| Tema | Decisão |
|---|---|
| Interface | WinUI 3 (Windows App SDK), .NET 10, sem pacote MSIX (*unpackaged*), *self-contained*. Sai uma pasta com `Doorman.exe` e DLLs. |
| Idioma | Código em inglês. Interface em pt-BR via `Strings\pt-BR\*.resw`. |
| Dados | Um SQLite, `doorman.db`, ao lado do executável (configuração, conexões, clientes, histórico, eventos). |
| Cofre | Criptografia por envelope: uma chave de dados aleatória, protegida pela senha mestra e/ou pelo Windows (DPAPI). A senha mestra é **opcional** (configurável). |
| Protocolo | MCP *Streamable HTTP* em `http://127.0.0.1:7410/mcp`, dentro do processo do app. Só escuta em loopback. |
| Qualquer IA | Cada IA é cadastrada como **cliente**, com token próprio. Para quem só fala stdio, há o `Doorman.Bridge.exe`. |
| Gerenciamento | Nunca exposto por HTTP. A porta serve **só** o endpoint MCP. |
| Escrita | Bloqueada por padrão. Liberada por conexão e por tipo de operação na tela **Permissões**. |

## 3. Arquitetura

```
 IA (Claude Code, Cursor, VS Code, Codex, Gemini...)
        │  MCP HTTP + Authorization: Bearer <token do cliente>
        ▼
 ┌──────────────────────── Doorman.exe ────────────────────────┐
 │ Doorman.Mcp ─► Doorman.Gateway ─► Doorman.Providers ─► Oracle / SQL Server / PostgreSQL / MySQL
 │   (auth,         (regras, permissões,  (ODP.NET,            │
 │    ferramentas)   aprovação, máscara,   SqlClient, Npgsql)  │
 │                   histórico)                                │
 │        ▲               │                                     │
 │        │      Doorman.Security (cofre)   Doorman.Storage (doorman.db)
 │ Doorman.App (WinUI 3: telas, bandeja, notificações)          │
 └──────────────────────────────────────────────────────────────┘
 IA só-stdio ─► Doorman.Bridge.exe ─► (HTTP) ─► Doorman.Mcp
```

### Projetos

| Projeto | Conteúdo | Depende de |
|---|---|---|
| `Doorman.Core` | Modelos, enums e interfaces (contratos). Sem lógica pesada. | — |
| `Doorman.Security` | `Vault` (cofre), `ClientTokenService`. | Core |
| `Doorman.SqlAnalysis` | `SqlAnalyzer`: separa instruções e classifica o que cada uma faz. `Completion/`: sugestões e marcas do Console sobre SQL incompleto. | Core |
| `Doorman.Storage` | SQLite: migrações e repositórios. | Core |
| `Doorman.Providers` | `OracleProvider`, `SqlServerProvider`, `PostgreSqlProvider` (Npgsql com a reescrita de SQL desligada: o texto aprovado vai como está, uma instrução por comando, e toda conexão liga `standard_conforming_strings`; `SSL Mode` e afins em `ExtraOptions`), `MySqlProvider` (MySqlConnector: leitura, escrita e `CALL` são preparados no servidor, que recusa duas instruções; `;` fora de texto é recusado antes de enviar; `LOCAL INFILE` desligado; toda conexão fixa o `sql_mode`, para `"` ser texto e `\` escapar como no analisador; gravar em tabela sem transação, como MyISAM, é recusado). Oracle com wallet: `User Id=/`, sem senha, `Tns_Admin` da pasta do apelido (`TnsLocator`); a pasta precisa ter o `sqlnet.ora` com `WALLET_LOCATION` e `SQLNET.WALLET_OVERRIDE=TRUE`. Sem apelido TNS encontrado, falha antes de conectar. | Core |
| `Doorman.Gateway` | `QueryGateway` (pipeline), `ApprovalBroker`, `ActivityMonitor`, `ColumnMasker`, limitador; serviços do Console. | Core, SqlAnalysis |
| `Doorman.Assistant` | Assistente de IA do dono (`AssistantService`): monta o texto, fala com o provedor (Anthropic ou compatível com OpenAI, só `HttpClient`) e registra. Nunca exposto por MCP. | Core, Gateway (só as máscaras e regras de tabela) |
| `Doorman.Mcp` | Servidor MCP (ASP.NET Core + SDK oficial `ModelContextProtocol.AspNetCore`), autenticação, ferramentas. | Core |
| `Doorman.App` | WinUI 3: composição (DI), telas, bandeja, notificações, inicialização. | todos |
| `Doorman.Bridge` | Console: ponte stdio ↔ HTTP para IAs que só falam stdio. | — |
| `tests\*.Tests` | xUnit, um por biblioteca. | — |

Todas as bibliotecas e testes: `net10.0-windows`. App: `net10.0-windows10.0.19041.0`, x64.

## 4. Cofre e senha mestra

- **Chave de dados (DEK):** 32 bytes aleatórios, gerados na criação do cofre. Cifra senhas de
  conexão, o SQL do histórico e as mensagens de erro do banco.
- **Formato cifrado:** `[versão 1 byte][nonce 12][texto cifrado][tag 16]`, AES-256-GCM.
- **Proteções da DEK** (uma ou as duas, guardadas na tabela `vault`):
  - **Senha mestra:** KEK = PBKDF2-SHA256(senha, salt 16 bytes, 600.000 iterações, 32 bytes);
    DEK cifrada com AES-GCM pela KEK.
  - **Windows (DPAPI):** DEK protegida com `ProtectedData.Protect`, escopo `CurrentUser`, entropia
    fixa `Doorman.Vault.v1`.
- **Modos (configuração "Pedir senha mestra ao abrir"):**

| Modo | Proteções gravadas | Ao abrir | Observação |
|---|---|---|---|
| Com senha mestra (recomendado) | só senha | pede a senha | A chave só existe na memória. |
| Sem senha mestra | DPAPI (+ senha, se você já tinha criado uma) | desbloqueia sozinho | Qualquer programa com o seu usuário do Windows — **inclusive o terminal de uma IA** — consegue decifrar. A tela mostra esse aviso. |

- Se existir senha mestra, ela continua valendo para **restaurar backup em outro computador**
  (a proteção DPAPI só funciona no mesmo usuário do Windows). Sem senha mestra, o backup só
  restaura no mesmo usuário; a tela avisa.
- Trocar o modo ou a senha **não recifra os dados**: só reembrulha a DEK.
- Esqueceu a senha mestra (e não há DPAPI): não há recuperação. A tela oferece **apagar o cofre**
  (exige digitar `APAGAR`), o que limpa conexões e o SQL cifrado do histórico.
- **Bloqueio automático:** após N minutos sem teclado/mouse no Windows (`GetLastInputInfo`), e
  opcionalmente quando o Windows é bloqueado (Win+L). No modo sem senha, "bloquear" funciona como
  uma pausa: desbloquear não pede nada.

## 5. Qualquer IA: clientes e tokens

- Endpoint: `http://127.0.0.1:<porta>/mcp` (padrão 7410), MCP *Streamable HTTP*.
- **Clientes de IA** cadastrados no app. Cada um recebe um token `dmn_<43 caracteres base64url>`
  (32 bytes aleatórios). O banco guarda só o SHA-256 e os 8 primeiros caracteres (para
  identificar). O token aparece **uma vez**, ao criar ou gerar de novo.
- Requisições sem token, com token desconhecido ou de cliente desativado: HTTP 401.
  Configuração "Exigir token dos clientes" (padrão: ligada). Desligada, aceita anônimos, que
  aparecem no histórico pelo nome que a IA informa no `initialize` do MCP.
- Cada cliente pode ser limitado a algumas conexões (vazio = todas).
- Cada cliente pode ser **somente leitura** (chave no diálogo do cliente; etiqueta na lista): só SELECT/WITH puros, mesmo que a conexão permita mais. O gateway recusa o resto com `ClientReadOnly`, antes de checar permissões e de pedir aprovação.
- **Proteção contra DNS rebinding:** requisição com cabeçalho `Origin` que não seja
  `http://127.0.0.1:<porta>` ou `http://localhost:<porta>` é recusada (403).
- O token **não é credencial de banco**: serve para identificar a IA e permitir desligá-la.
  Ele fica na configuração da IA, que pode lê-lo.
- **Configuração pronta para copiar** (tela Clientes), conferindo a sintaxe na documentação de cada
  ferramenta na hora de implementar:
  - Claude Code: `claude mcp add --transport http doorman http://127.0.0.1:7410/mcp --header "Authorization: Bearer <token>"`
  - Cursor (`mcp.json`), VS Code / Copilot (`mcp.json`, `"type": "http"`), Gemini CLI
    (`settings.json`, `httpUrl` + `headers`), Codex CLI (`config.toml`).
  - Claude Desktop e outras só-stdio: `Doorman.Bridge.exe --url http://127.0.0.1:7410/mcp`
    com o token na variável `DOORMAN_TOKEN`.
  - Genérico: URL + cabeçalho.
- **Configurar automaticamente** (tela Clientes, projeto `Doorman.ClientConfig`): depois de criar ou gerar
  novo token (e pelo menu "…", que gera um token novo), lista as ferramentas detectadas, mostra só a
  diferença da entrada `doorman` (token oculto) e grava. Arquivos: Claude Code `~\.claude.json` (CLI
  `claude mcp add` só quando o arquivo ainda não existe), Claude Desktop `claude_desktop_config.json`
  (comum e pacote da loja), Cursor `~\.cursor\mcp.json`, VS Code `%APPDATA%\Code\User\mcp.json`, Codex
  `~\.codex\config.toml` (`http_headers` com o token), Gemini `~\.gemini\settings.json`. Mescla sem
  perder outras entradas, atualiza todas as entradas `doorman` (usuário e projetos do Claude Code), copia
  `<arquivo>.doorman-bak-<data>` antes de alterar, não grava se já estiver igual e não toca em arquivo
  inválido ou com comentários. Os arquivos gravados ficam em `ConfigTargets` (evento `ClientConfigWritten`);
  um arquivo pertence a um só cliente (a entrada se chama sempre `doorman`). Gerar novo token oferece
  **Atualizar as configurações** desses arquivos. `--client-config-root <pasta>` troca a pasta do usuário,
  `%APPDATA%` e `%LOCALAPPDATA%` e dispensa qualquer CLI.

## 6. Ferramentas MCP

Respostas em JSON (texto). Recusas voltam com `isError: true` e um JSON
`{ "outcome", "reason", "detail", "message" }`, com `message` em inglês explicando o que a pessoa
precisa liberar no Doorman.

| Ferramenta | Parâmetros | O que faz | Anotações MCP |
|---|---|---|---|
| `list_connections` | — | Conexões ativas e permitidas para este cliente: `name`, `kind`, `environment`, `description`, `instructions`, `maxRows`, `allowedOperations`, `approvalRequired`. Para cliente somente leitura, as permissões efetivas: só `SELECT`. Nunca servidor, usuário ou senha. `instructions` são as notas do usuário sobre a conexão; a descrição da ferramenta manda a IA ler e seguir. | read-only |
| `list_tables` | `connection`, `schema?`, `nameFilter?` (com `%`) | Tabelas e views (esquema, nome, tipo, comentário), respeitando esquemas permitidos e tabelas bloqueadas. Máx. 500. | read-only |
| `describe_table` | `connection`, `table` (`ESQUEMA.TABELA` ou `TABELA`) | Colunas (tipo, tamanho, nulo, comentário), chave primária, chaves estrangeiras, índices. | read-only |
| `find_columns` | `connection`, `pattern` (LIKE, com `%`), `schema?` | Colunas cujo nome combina com o padrão (esquema, tabela, coluna, tipo), respeitando esquemas permitidos e tabelas bloqueadas. Padrão com no mínimo 3 caracteres fora os `%`. Máx. 200; `truncated` quando pode haver mais. Oracle: `ALL_TAB_COLUMNS`; SQL Server: `sys.columns`; PostgreSQL: `pg_attribute` (com `ILIKE`); MySQL: `information_schema.COLUMNS`. | read-only |
| `get_source` | `connection`, `object` (`ESQUEMA.NOME` ou `NOME`), `startLine?`, `maxLines?` | Código de view, procedure, function, package (spec e body) ou trigger: `lines`, `startLine`, `totalLines`, `nextStartLine` (quando há mais). Máx. 400 linhas por chamada. Código cifrado (Oracle `wrapped`, SQL Server `WITH ENCRYPTION`) volta com `isEncrypted: true` e sem linhas. Esquema não permitido ou tabela bloqueada é recusado. Oracle: `ALL_SOURCE` e `ALL_VIEWS.TEXT`; SQL Server: `sys.sql_modules`; PostgreSQL: `pg_get_viewdef`, `pg_get_functiondef` (todas as sobrecargas) e `pg_get_triggerdef`; MySQL: `SHOW CREATE`. | read-only |
| `run_query` | `connection`, `sql`, `maxRows?` | Exatamente **um** SELECT/WITH de leitura. Qualquer outra coisa é recusada (use `execute_sql`). | read-only |
| `explain_query` | `connection`, `sql` | Plano de execução de **um** SELECT/WITH, sem executar. Mesmas regras do `run_query`, sem aprovação. Resposta: `{ "plan": ["linha 1", "linha 2"], "elapsedMs": 12 }`. | read-only |
| `execute_sql` | `connection`, `sql`, `maxRows?` | Qualquer instrução **permitida** na tela Permissões. Leituras puras seguem o caminho de leitura. Cliente somente leitura: qualquer instrução que não seja leitura pura é recusada (`ClientReadOnly`). | destructive |
| `list_saved_queries` | `connection?` | Consultas salvas que o cliente pode rodar (conexão ativa e permitida): `name`, `description`, `connection`, `parameters` (`name`, `type` = `text`/`number`/`date`, `required`, `defaultValue`). **Nunca o SQL.** | read-only |
| `run_saved_query` | `name`, `parameters?` (objeto nome → valor) | Roda a consulta salva pelo nome, com os parâmetros **vinculados** (nunca concatenados no SQL). Mesmo caminho do `execute_sql`: o SQL é analisado de novo a cada execução e valem as permissões da conexão, tabelas bloqueadas, cliente somente leitura, máscara e aprovação. Resposta no formato do `execute_sql`. Nenhuma ferramenta cria ou altera consultas salvas. | destructive |

Formato de `run_query`:

```json
{ "columns": [{ "name": "HANDLE", "type": "NUMBER" }], "rows": [[1], [2]],
  "rowCount": 2, "truncated": false, "maskedColumns": ["CPF"], "elapsedMs": 35 }
```

Formato de `execute_sql`:

```json
{ "committed": true, "statements": [
  { "index": 0, "kind": "Update", "affectedRows": 3, "elapsedMs": 12 },
  { "index": 1, "kind": "Select", "result": { "columns": [], "rows": [], "rowCount": 0, "truncated": false, "maskedColumns": [] } } ] }
```

Parâmetros de `run_saved_query`: `text` aceita só texto; `number` aceita número JSON (ou texto numérico) e vai como inteiro ou
decimal; `date` aceita texto `aaaa-MM-dd` ou `aaaa-MM-ddTHH:mm:ss`. Parâmetro obrigatório sem valor e sem padrão, valor de tipo errado
ou nome não declarado: recusa `SavedQueryInvalid`, antes de qualquer acesso ao banco. Parâmetro opcional omitido e sem padrão vai como NULL.
No Oracle o nome é vinculado como `:nome` (`BindByName`); no SQL Server como `@nome`; no PostgreSQL o `@nome` vira `$1`, `$2`... (fora de textos e comentários) e o valor vai posicional; no MySQL vira `?`, do mesmo jeito. Só os parâmetros que a instrução cita são vinculados.

Conversão de valores: números → número JSON (Oracle `NUMBER` fora do `decimal` → texto; PostgreSQL `numeric` fora do `decimal` → `double`; MySQL `DECIMAL` fora do `decimal` → texto); datas →
ISO 8601; PostgreSQL: arrays (`{1,2,NULL}`), bits, hstore e intervalos com meses → texto; MySQL: datas com zero (`0000-00-00`) → texto; binários → `"<binary N bytes>"`; LOB de texto → até 4.000 caracteres (com `…` se cortou).

## 7. Permissões (tela Permissões)

Por conexão. Leitura (SELECT/WITH) é sempre permitida. Cada item abaixo tem **Permitir** (padrão:
desligado) e **Pedir aprovação** (padrão ao ligar: marcado).

| Permissão (`SqlPermission`) | Tela | Cobre |
|---|---|---|
| `Insert` | Inserir registros | INSERT |
| `Update` | Alterar registros | UPDATE |
| `Delete` | Excluir registros | DELETE |
| `Merge` | Mesclar registros | MERGE |
| `Ddl` | Alterar estrutura | CREATE, ALTER, DROP, TRUNCATE, RENAME, GRANT, REVOKE, COMMENT; `SELECT ... INTO` do SQL Server e do PostgreSQL (no MySQL é recusado) |
| `ProceduralCode` | Executar código | Blocos PL/SQL (`BEGIN`/`DECLARE`), lotes T-SQL com controle de fluxo, `EXEC`/`EXECUTE`/`CALL`; no PostgreSQL `DO`, e no PostgreSQL e no MySQL chamada de função que não está na lista das embutidas; no Oracle e no SQL Server, funções que alcançam dados por texto (seção 9) |
| `MultipleStatements` | Várias instruções por chamada | Mais de uma instrução no mesmo `sql` |
| `RowLocking` | Travar registros | `SELECT ... FOR UPDATE` (no PostgreSQL também `FOR NO KEY UPDATE`/`SHARE`/`KEY SHARE` e `pg_advisory_*`; no MySQL também `FOR SHARE`, `LOCK IN SHARE MODE` e `GET_LOCK`), dicas `UPDLOCK`/`XLOCK`/`HOLDLOCK`/`TABLOCKX` (`LOCK TABLE` é sempre recusado) |
| `RemoteObjects` | Acessar outros bancos | database link (`tabela@link`), nome com 4 partes, `OPENQUERY`/`OPENROWSET`/`OPENDATASOURCE`; no PostgreSQL `dblink*` e FDW (`SERVER`, `FOREIGN TABLE`, `USER MAPPING`, `IMPORT FOREIGN SCHEMA`); no MySQL tabela `FEDERATED`/`CONNECTION` e `SERVER` |

Regras de execução:

- **Uma chamada = uma transação.** Leitura: Oracle e PostgreSQL `SET TRANSACTION READ ONLY` + rollback; MySQL `START TRANSACTION READ ONLY` + rollback, numa
  sessão também somente leitura (a DDL faz commit antes da checagem, então só a transação não a barra);
  SQL Server transação + rollback. Escrita: transação; commit só se tudo deu certo.
- **Máx. de linhas afetadas** (regra da conexão, padrão 100): somando as instruções, se passar,
  rollback de tudo e recusa com `AffectedRowsLimitExceeded`.
- **DDL só sozinha** na chamada (no Oracle e no MySQL a DDL confirma tudo na hora e não tem como desfazer).
  A tela avisa.
- **Executar código** não tem como ser inspecionado por dentro: o limite de linhas afetadas não se
  aplica e o bloco pode fazer commit por conta própria. A tela avisa.
- `COMMIT`, `ROLLBACK`, `SAVEPOINT`, `SET TRANSACTION`, `ALTER SESSION` e instruções não
  reconhecidas: **sempre recusadas** (o Doorman controla a transação). No PostgreSQL também `SET`/`RESET`
  (inclusive `SET ROLE` e `SET SESSION AUTHORIZATION`), `set_config`, `COPY`, `ALTER SYSTEM`, `LOCK`, `EXPLAIN`,
  cursores, `PREPARE`/`EXECUTE`, `LISTEN`/`NOTIFY`, `VACUUM`/`ANALYZE`. No MySQL
  também `SET`, `USE`, `SHOW`, `LOAD DATA`, `HANDLER`, `LOCK TABLES`, `DO`, `SELECT ... INTO`, `DELIMITER` e rotinas com `BEGIN ... END`.
- Aprovação exigida se qualquer permissão usada pedir aprovação, ou, em leituras, se a regra
  "Pedir aprovação para leitura" estiver ligada (ligada por padrão em conexões de Produção).
- **Pedir aprovação acima de N linhas estimadas** (por conexão, desligado por padrão, `ConnectionRules.MaxEstimatedRows`):
  só para pedidos de IA que apenas leem (`run_query`, `execute_sql` e consultas salvas; lote com gravação e Console, não). O banco estima as linhas sem
  executar, como usuário principal, em até 5 s no total (menos, se o timeout da conexão for menor). Estimativa **maior**
  que o limite pede aprovação, com "Estimativa: N linhas". Sem estimativa (sem permissão, erro, tempo esgotado):
  `EstimateFailureAction`, **Rodar mesmo assim** (padrão) ou **Pedir aprovação** (com "A estimativa de linhas falhou"). Oracle: `EXPLAIN PLAN` com rollback,
  cardinalidade da linha 0; SQL Server: `StatementEstRows` do `SHOWPLAN_XML`; PostgreSQL: `Plan Rows` do nó raiz. Várias
  leituras num pedido: soma. Parâmetros entram sem os valores: no Oracle, binds soltos; no SQL Server, só
  declarados com o tipo. **Consulta salva com parâmetros no PostgreSQL fica
  sem estimativa** e segue `EstimateFailureAction`.
- **Aprovar e liberar parecidas** (janela, notificação e Em uso): aprova o pedido e, por `GrantMinutes` (padrão 10 min),
  deixa os pedidos **parecidos** rodarem sem perguntar. Parecido (`GrantScope`) = mesmo cliente registrado, mesma conexão,
  mesmas permissões exigidas e o mesmo conjunto de instruções, cada uma comparada pelo tipo, pela trava de linhas e pelos
  objetos (`ReferencedObjects`, aproximado; sem diferenciar maiúsculas, com o esquema como escrito: `T` ≠ `APP.T`). Assim
  UPDATE nunca cobre DELETE, um objeto ou instrução a mais não casa e `UPDATE A; DELETE B` não cobre `DELETE A; UPDATE B`.
  Só podem ser liberados SELECT (com ao menos um objeto) e UPDATE/DELETE que citam **exatamente um** objeto (com mais de
  um, a lista não separa a tabela gravada das lidas; `TOP` e `ONLY` também ficam de fora). INSERT (no `INSERT B SELECT
  ... FROM A` do SQL Server a análise só cita `A`), MERGE, DDL, `SELECT ... INTO`, EXEC, blocos de código, objetos remotos
  e clientes anônimos não oferecem a opção. A liberação pula **só** a pergunta:
  todos os passos anteriores e o limite de linhas alteradas continuam valendo. Fica só na memória, aparece no **Em uso**
  com **Revogar** e acaba ao expirar, ao bloquear o cofre, ao pausar e ao fechar o Doorman; enquanto bloqueado ou
  pausado, a opção só aprova. Eventos `GrantCreated`/`GrantRevoked` (assunto: a conexão; nunca SQL nem valores).
- Conexão de Produção com permissão de escrita sem aprovação: a tela mostra alerta.
- **Mostrar prévia antes de aprovar** (por conexão, padrão desligado, `ConnectionRules.PreviewWritesBeforeApproval`):
  quando a aprovação é exigida e **todas** as instruções são INSERT/UPDATE/DELETE/MERGE, o Doorman
  executa primeiro, numa transação aberta, e pergunta com o número de linhas que serão alteradas.
  Aprovar faz commit; negar, expirar ou cancelar desfaz. As linhas ficam travadas até a resposta (a tela
  avisa). DDL, código, EXEC, lotes com SELECT e leituras continuam com aprovação antes de executar.
  Com **uma** instrução UPDATE ou DELETE, a aprovação mostra também uma **amostra**: até 5 linhas como estavam
  (antes) e, no UPDATE, como ficarão (depois), com a mesma máscara de colunas e de conteúdo dos resultados. SQL
  Server: `OUTPUT deleted.*, inserted.*` (DELETE: `deleted.*`) acrescentado à instrução; Oracle: só UPDATE/DELETE de
  uma tabela, lê os `ROWID` das linhas-alvo (com a condição do WHERE) antes e relê essas linhas depois, na mesma
  transação; PostgreSQL: só UPDATE/DELETE de uma tabela comum (sem view, partição-mãe, herança nem regra), lê as
  linhas-alvo com a condição do WHERE antes e, no UPDATE, relê pela chave primária depois (o UPDATE grava uma nova
  versão da linha, com outro `ctid`, e o `RETURNING` mudaria a instrução); cada leitura roda num savepoint que é
  sempre desfeito, porque um erro aborta a transação inteira. Volta para **só a contagem** no MySQL, em INSERT, MERGE,
  lotes, tabela com trigger ativa no SQL Server (`OUTPUT` sem `INTO` falha) ou `XACT_ABORT` ligado, instrução que
  já tem `OUTPUT`/`RETURNING`, dblink, partição, subconsulta como alvo, `WITH`, `ONLY`, `UPDATE ... FROM`/`DELETE
  ... USING`, UPDATE sem chave primária ou que altera a chave (PostgreSQL), ou qualquer forma que o Doorman não saiba tratar com segurança, e também se a leitura
  da amostra falhar ou se o SQL Server recusar o `OUTPUT` antes de alterar qualquer linha (coluna calculada com
  função, usuário sem SELECT: volta a um savepoint e roda a instrução como sempre). A amostra nunca muda o efeito,
  a contagem, o limite de linhas afetadas nem o desfazer; não vai para a IA, para o histórico, para o log nem para
  a notificação do Windows.
- **Usuário para gravar** (opcional, no editor: usuário e senha, `WriteUsername`/`EncryptedWritePassword`): pedidos
  só de leitura (toda instrução um SELECT simples, o mesmo teste que abre a transação somente leitura) usam **sempre**
  o usuário principal; qualquer outro pedido (INSERT/UPDATE/DELETE/MERGE, DDL, código, EXEC, `SELECT ... INTO`,
  `FOR UPDATE`, lotes mistos), inclusive a prévia e as consultas salvas que gravam, roda com o usuário para gravar,
  e só depois das permissões e da aprovação. Ele sempre entra com usuário e senha, mesmo quando o principal usa a
  wallet ou a autenticação do Windows. Sem usuário para gravar, tudo como antes. `explain_query`, `list_tables`,
  `describe_table`, `find_columns`, `get_source` e "Testar conexão" usam só o principal. O Doorman não diz à IA qual
  usuário rodou; a mensagem de erro do banco, que vai para a IA como hoje, pode citar o login.
- Lembrete fixo na tela: **o usuário do banco é a barreira de verdade**. O botão "Verificar
  privilégios" diz se ele consegue gravar; com usuário para gravar, confere os dois e avisa se o principal (o das
  leituras) consegue gravar ou se o de gravação não consegue.

## 8. Pipeline de cada pedido (`QueryGateway`)

Na ordem; a primeira falha encerra o pedido, que vai para o histórico com o motivo
(`BlockReason`):

1. Cofre desbloqueado → `VaultLocked`
2. Doorman não pausado → `Paused`
3. Conexão existe (nome, sem diferenciar maiúsculas) → `UnknownConnection`
4. Conexão ativa e dentro do prazo de "Ativar por" → `ConnectionDisabled`
5. Cliente pode usar essa conexão → `ClientNotAllowed`
6. Limite de pedidos por minuto (janela deslizante de 60 s, por conexão) → `RateLimited`
7. SQL analisado sem erro → `ParseError` / `StatementNotAllowed`
8. `run_query` só aceita um único SELECT de leitura → `RunQueryRequiresSingleSelect`
9. Esquemas permitidos e tabelas bloqueadas → `SchemaNotAllowed` / `TableBlocked`. Regra com esquema (`VENDAS.SEGREDO`, ou
   `BANCO.VENDAS.SEGREDO`) barra também o nome sem ele (`SEGREDO`, `BANCO..SEGREDO`): a parte que falta pode ser aquela, e a
   recusa pede o nome completo. Outro esquema escrito (`RH.SEGREDO`) passa. `VENDAS.*` barra todo nome sem esquema, menos `DUAL`
10. DDL sozinha → `DdlMustBeAlone`
11. Todas as permissões necessárias liberadas → `PermissionDenied` (detalhe: qual)
12. Aprovação, se exigida → `ApprovalDenied` / `ApprovalExpired`. Uma liberação ativa que cobre o pedido (seção 7)
    aprova na hora, sem perguntar, e o histórico marca `ViaGrant`. Em pedido só de leitura (`run_query`, `execute_sql`, consulta salva), com
    limite de linhas estimadas na conexão, a estimativa vem logo antes: pode exigir a aprovação, aparece nela (uma só
    pergunta) e vai para o histórico (`EstimatedRows`). Cancelar durante a estimativa encerra o pedido
13. Execução com timeout e cancelamento → `Timeout` / `CancelledByUser` / `AffectedRowsLimitExceeded` /
    `DatabaseError`. Leitura pelo usuário principal; o resto pelo usuário para gravar, se houver (seção 7), cuja
    senha só é decifrada aqui
14. Máscara de colunas e corte de linhas
15. Histórico (SQL e erro cifrados), "último uso" da conexão e atividade do cliente

Com a prévia ligada (seção 7), os passos 12 e 13 se fundem em `ExecuteWithConfirmationAsync`: o provedor roda as
instruções numa transação, confere o limite de linhas afetadas (acima dele: desfaz, erro, **sem pedir aprovação**),
e só então o gateway abre a aprovação com `PreviewAffectedRows` = total de linhas; aprovar → commit; negar, expirar,
cancelar (cliente ou "Em uso") ou qualquer exceção → rollback. Com uma só instrução, o pedido leva
`SampleRows` = 5 e a aprovação recebe a `Sample` do provedor (passo 14, máscara, aplicado antes de mostrar); o
resultado devolvido à IA sai sem ela. Uma liberação ativa continua aprovando na hora, com ou sem amostra. O histórico
guarda o desfecho real (e as linhas, se houve commit). **O timeout da conexão (`TimeoutSeconds` + folga) vale só para as instruções e para o commit**: o
`StatementDeadline` é suspenso durante a espera e recomeça, com janela nova, para o commit. A espera é limitada
só pela expiração da aprovação (Configurações → Aprovações) e pelo cancelamento do cliente.

`list_tables`, `describe_table`, `find_columns` e `get_source` passam pelos passos 1–6 e 9 e também vão para o histórico (com o nome da ferramenta). Nos resultados do `find_columns` as regras de esquema e tabela filtram; no `get_source` barram o objeto (antes de consultar e, para nome sem esquema, de novo com o esquema que o banco devolveu).

`list_saved_queries` passa pelos passos 1–2 e filtra pelas conexões ativas e permitidas ao cliente (com `connection`: 3–5); vai para o histórico com o nome da ferramenta.

`run_saved_query` acha a consulta pelo nome (inexistente, ou em conexão que o cliente não pode usar: `SavedQueryInvalid`, com a mesma mensagem), passa pelos passos 3–6, confere os parâmetros (`SavedQueryInvalid`) e segue os passos 7–15 como o `execute_sql` com o SQL guardado, inclusive a prévia de escrita. O histórico guarda o SQL (cifrado) e **nunca os valores dos parâmetros**. **Dispensar aprovação** pula só o passo 12 (com a estimativa) e só enquanto o SHA-256 do SQL atual for igual ao gravado quando a chave foi ligada; mudou o SQL (ou a conexão), a dispensa deixa de valer. Todas as outras regras continuam valendo.

`explain_query` passa pelos passos 1–11 (mesmas regras do `run_query`, inclusive `RunQueryRequiresSingleSelect`) e depois chama o provedor com o timeout da conexão, **sem o passo 12**: não executa a consulta, então não pede aprovação nem com "aprovar leituras" ligado. Sem máscara (não há dados). Vai para o histórico com a ferramenta `explain_query`. Oracle: `EXPLAIN PLAN ... INTO PLAN_TABLE` numa transação normal com rollback, lido por `DBMS_XPLAN.DISPLAY`. SQL Server: `SET SHOWPLAN_TEXT ON`; sem a permissão SHOWPLAN o erro do banco volta como `DatabaseError`. PostgreSQL: `EXPLAIN (FORMAT TEXT)` (sem `ANALYZE`) numa transação somente leitura com rollback.

## 9. Análise de SQL (`SqlAnalyzer`)

Melhor esforço, mas testado a fundo. Não substitui as permissões do usuário do banco.

- **Tokenizador** que ignora comentários (`--`, `/* */`, incluindo dicas `/*+ */`), textos
  (`'...'` com `''`, `N'...'`, Oracle `q'[...]'`, `q'{...}'`, `q'(...)'`, `q'<...>'`, `q'!...!'`),
  identificadores entre aspas (`"..."`) e colchetes (`[...]`). PostgreSQL: `$$...$$` e `$tag$...$tag$`, `E'...'`
  (com `\'` e continuação), comentários `/* */` aninhados, `::`, parâmetros `$1`; `$` solto é erro.
  MySQL: `` `nome` ``, `"texto"`, `\` como escape, comentário `#`, `--` só com espaço depois; `/*! ... */`, `/*+ ... */`,
  `?` e `:=` são recusados.
- **Separação:** `;` no nível zero. Oracle: blocos que começam com `BEGIN`, `DECLARE` ou
  `CREATE [OR REPLACE] PROCEDURE|FUNCTION|PACKAGE|TRIGGER|TYPE` vão até uma linha só com `/` ou o
  fim. SQL Server: linhas só com `GO` separam lotes; lote com `DECLARE`, `BEGIN`, `IF`, `WHILE`,
  `SET @`, `PRINT`, `THROW`, `RAISERROR` vira um único `ProceduralBlock`. `;` soltos no começo
  (`;WITH`) são ignorados. PostgreSQL: só `;` no nível zero (`DO $$ ... $$` e corpos de função
  entre `$$` são uma instrução). Texto vazio → erro.
- **Classificação** pela primeira palavra de cada instrução: `SELECT` / `WITH` (no `WITH`, achar a
  instrução principal depois das CTEs, no nível zero de parênteses: SELECT, INSERT, UPDATE,
  DELETE, MERGE), `INSERT`, `UPDATE`, `DELETE`, `MERGE`, DDL, `BEGIN`/`DECLARE` (bloco),
  `EXEC`/`EXECUTE`/`CALL`, `COMMIT`/`ROLLBACK`/`SAVEPOINT`/`SET TRANSACTION` (controle de
  transação), o resto → `Other`.
- **Sinais extras:** `FOR UPDATE` no nível zero, dicas de trava; `@` depois de
  identificador fora de texto no Oracle (database link); nome com 4 partes ou `OPENQUERY` /
  `OPENROWSET` / `OPENDATASOURCE` no SQL Server; `SELECT ... INTO` no SQL Server.
- **PostgreSQL:** CTE que grava (`WITH x AS (DELETE ...)`) exige a permissão de cada escrita e conta como
  código (o limite de linhas não a vê); `SELECT ... INTO` cria tabela; `FOR UPDATE/SHARE` (em qualquer nível) e
  `pg_advisory_*` são trava; `ON CONFLICT DO UPDATE` exige Alterar; chamada de função fora da lista das embutidas
  (ou de esquema que não seja `pg_catalog`) é código, e um SELECT com ela deixa de ser leitura; `dblink*` e FDW
  são outro banco. Na dúvida, a classificação mais restrita, nunca leitura.
- **MySQL:** `REPLACE` exige Inserir e Excluir; `ON DUPLICATE KEY UPDATE` exige também Alterar; função fora da lista das
  embutidas, com esquema, entre crases ou separada do `(` é código (`SLEEP`, `BENCHMARK`, `LOAD_FILE`, `GET_LOCK` ficam fora
  da lista); `UPDATE a, b` e `DELETE a FROM a JOIN b` listam todas as tabelas, e o alvo do DELETE que não for uma tabela
  do comando é recusado. Diferenças do MariaDB: `RETURNING`, `FOR SYSTEM_TIME`, `NEXT VALUE FOR` e `/*M! ... */` são recusados;
  sem `EXPLAIN FORMAT=TREE`, o plano vem do `EXPLAIN` comum.
- **Objetos referenciados:** identificadores depois de `FROM`, `JOIN`, `INTO`, `UPDATE`,
  `MERGE INTO`, `USING`, `DELETE [FROM]`, `TABLE` e todos os itens das listas com vírgula no `FROM` (também depois
  de subconsulta, função ou `TABLESAMPLE`) e as junções entre parênteses, em qualquer nível. Um nome de CTE só some da
  lista onde o servidor usa a CTE (`CteScopes`: escopo, ordem na lista, `RECURSIVE`, autorreferência); fora dali, ou com
  esquema, é a tabela. Só palavra reservada do banco termina a lista (`FROM a start, b` no SQL Server tem duas tabelas).
  O que não for entendido numa posição de `FROM`/`JOIN` recusa o comando (`StatementNotAllowed`).
  Normalizados (sem aspas/colchetes; maiúsculas para nomes Oracle sem aspas, minúsculas para PostgreSQL, como escrito no MySQL).
- **Funções que alcançam dados por texto** são código, e um SELECT com elas deixa de ser leitura. Oracle (`OracleFunctions`):
  `PACOTE.F(...)` e `ESQUEMA.F(...)` fora da lista das inofensivas (um sinônimo pode dar qualquer nome ao `DBMS_XMLGEN`);
  sem ponto, só as embutidas perigosas (`DBURITYPE`, `BFILENAME`, `EXTERNAL`...), o XQuery que chama `collection`, `doc` ou
  `view`, e função direto no `FROM` (macro SQL, polimórfica; os nomes passados a ela são listados). Chamada sem argumento
  nunca é código. Função do usuário sem ponto continua leitura, como uma view. SQL Server (`SqlServerFunctions`):
  histograma de estatística, log de transações, índice de texto, descrição de consulta em texto e leitura de arquivos.
- **Mesma divisão do servidor:** SQL Server aninha `/* */`, termina `--` em CR, lê `0x1JOIN` como `0x1 JOIN`, aceita
  `db..t`, `..t` e nome com espaço no fim ou letras de largura inteira. São recusados: `U&"..."` (PostgreSQL), número colado
  a palavra quando é ambíguo e CR solto em `--` (Oracle), caractere de controle fora de texto e mais de 500 parênteses
  aninhados.
- **Comando colado sem `;`** (SQL Server): depois de um SELECT ou de uma gravação, `DBCC`, `WAITFOR`, `BACKUP`, `KILL`,
  `RECONFIGURE` e afins, e `SET` depois de um SELECT, são recusados, como já eram `EXEC` e as gravações.
- **Gravação dentro do `FROM`** (SQL Server, `FROM (DELETE t OUTPUT ...) d`): código, e exige também a permissão dela.
- **Tabela gravada:** sempre na lista. SQL Server: lida da palavra principal (`INSERT` sem `INTO`, `TOP (n)
  [PERCENT]`, `MERGE` sem `INTO`); alias de `UPDATE`/`DELETE` vira a tabela do `FROM` do mesmo nível só quando é
  certo (senão o nome fica como escrito); alvo que é CTE vale pelas tabelas dela; lote procedural também lista o
  alvo de cada gravação dentro dele; `UPDATE STATISTICS` é recusado. Oracle: `ONLY (v)` dá a view e `TABLE(...)`
  as tabelas de dentro. PostgreSQL: o alvo com nome de CTE é a tabela real (o servidor não usa a CTE ali).
  Gravação cujo alvo não dá para ler (função no lugar da tabela, CTE sem tabela, nenhum objeto) é recusada
  (`StatementNotAllowed`): nunca conta como tocando menos do que toca.
- **Permissões exigidas** derivadas da classificação (seção 7). `TransactionControl` e `Other` →
  `StatementNotAllowed`.

## 10. Dados (`doorman.db`)

SQLite com WAL, uma conexão por operação, datas em texto ISO 8601 UTC, GUIDs em texto.

```sql
schema_version(version INTEGER NOT NULL)
settings(key TEXT PRIMARY KEY, value TEXT NOT NULL)
vault(id INTEGER PRIMARY KEY CHECK (id = 1), salt BLOB NOT NULL, iterations INTEGER NOT NULL,
      password_wrapped_key BLOB, windows_wrapped_key BLOB, created_at TEXT NOT NULL)
connections(id TEXT PRIMARY KEY, name TEXT NOT NULL UNIQUE COLLATE NOCASE, description TEXT NOT NULL,
      kind TEXT NOT NULL, environment TEXT NOT NULL, data_source TEXT NOT NULL, database TEXT,
      username TEXT, use_windows_auth INTEGER NOT NULL, encrypted_password BLOB,
      is_enabled INTEGER NOT NULL, enabled_until TEXT, last_used_at TEXT,
      rules_json TEXT NOT NULL, permissions_json TEXT NOT NULL, created_at TEXT NOT NULL, updated_at TEXT NOT NULL)
ai_clients(id TEXT PRIMARY KEY, name TEXT NOT NULL, kind TEXT NOT NULL, token_hash BLOB NOT NULL UNIQUE,
      token_prefix TEXT NOT NULL, is_enabled INTEGER NOT NULL, allowed_connections_json TEXT NOT NULL,
      created_at TEXT NOT NULL, last_seen_at TEXT)
history(id INTEGER PRIMARY KEY AUTOINCREMENT, timestamp TEXT NOT NULL, client_id TEXT, client_name TEXT NOT NULL,
      connection_id TEXT, connection_name TEXT, tool TEXT NOT NULL, operations TEXT NOT NULL,
      encrypted_sql BLOB, duration_ms INTEGER, row_count INTEGER, affected_rows INTEGER,
      outcome TEXT NOT NULL, reason TEXT, reason_detail TEXT, encrypted_error BLOB)
      -- índices: timestamp, connection_id, client_id, outcome
events(id INTEGER PRIMARY KEY AUTOINCREMENT, timestamp TEXT NOT NULL, type TEXT NOT NULL, subject TEXT)
```

**Migração 3** (versão 0.3; migrações 1 e 2 são as das versões anteriores):

```sql
connections: + tns_alias TEXT, write_username TEXT, write_password BLOB, extra_options TEXT NOT NULL DEFAULT ''
ai_clients:  + config_targets TEXT NOT NULL DEFAULT '[]'          -- JSON: arquivos de configuração gravados
history:     + estimated_rows INTEGER, via_grant INTEGER NOT NULL DEFAULT 0
saved_queries(id TEXT PRIMARY KEY, name TEXT NOT NULL UNIQUE COLLATE NOCASE, description TEXT NOT NULL DEFAULT '',
      connection_id TEXT NOT NULL, encrypted_sql BLOB NOT NULL, parameters TEXT NOT NULL DEFAULT '[]',
      skip_approval INTEGER NOT NULL DEFAULT 0, approved_sql_hash BLOB, created_at TEXT NOT NULL, updated_at TEXT NOT NULL)
```

**Migração 4** (Console SQL): `history: + origin TEXT NOT NULL DEFAULT 'Ai'` — quem fez o pedido (`Ai` ou
`Console`); o que já existia fica como `Ai`.

**Migração 5** (assistente de IA): `connections: + assistant_allowed INTEGER NULL` (nulo = padrão do ambiente:
permitido só em Desenvolvimento, inclusive nas conexões que já existiam) e `history: + assistant_provider,
assistant_model, assistant_input_chars, assistant_output_chars, assistant_cost_usd` (só com `origin = 'Assistant'`,
que fica fora das estatísticas do Painel). Em `settings`, duas linhas próprias: `assistant_key` (chave cifrada pelo
cofre) e `assistant_calls` (dia local e número de chamadas).

- O SQL das consultas salvas é cifrado pelo cofre, como o do histórico; apagar uma conexão apaga as consultas dela.
- `write_password` é cifrada pelo cofre como `encrypted_password`. As regras novas (`MaskedValueKinds`,
  `MaxEstimatedRows`, `EstimateFailureAction`) ficam em `rules_json`, e as configurações novas no JSON de `settings`.
- O resultado das consultas **nunca** é gravado.
- Busca por texto no SQL do histórico: feita em memória sobre o filtro já aplicado (o SQL é
  cifrado), limitada aos 5.000 registros mais recentes do filtro.
- Limpeza diária do histórico conforme a retenção (padrão 90 dias).

## 11. Telas (pt-BR)

Visual Windows 11: `NavigationView` à esquerda, fundo Mica, barra de título própria com o nome, um
selo de situação (Ativo / Pausado / Bloqueado) e o botão Pausar. Cartões no estilo do app
Configurações (`CommunityToolkit.WinUI.Controls.SettingsControls`). Tema Sistema/Claro/Escuro.
Fonte de SQL: Cascadia Mono.

1. **Primeira execução (assistente)** — boas-vindas → escolher proteção: "Senha mestra
   (recomendado)" ou "Sem senha mestra" (com o aviso da seção 4) → criar senha com confirmação e
   medidor de força → porta → "Cadastre sua primeira conexão".
2. **Desbloqueio** — campo de senha, Enter desbloqueia, erro em `InfoBar`; "Esqueci a senha" leva
   ao apagar cofre.
3. **Painel** — cartões de situação (cofre, servidor MCP com porta e botão copiar URL, clientes
   conectados, aprovações pendentes); números do dia (consultas, bloqueadas, negadas, erros, tempo
   médio); gráfico de barras das últimas 24 h; **Mais lentas hoje** (5 pedidos executados mais lentos);
   **Bloqueios por cliente** (hoje); últimas 10 consultas.
4. **Conexões** — cartões com nome, ícone do tipo, selo do ambiente (Desenvolvimento verde,
   Homologação âmbar, Produção vermelho), descrição, último uso, chave **Ativa** e menu
   "Ativar por" (1 h, 4 h, até o fim do dia, até desligar); testar conexão (resultado no cartão), editar,
   duplicar, **copiar senha** (seção 19), excluir. Busca (nome, descrição, endereço; sem diferenciar maiúsculas e acentos) e filtros de
   ambiente, tipo e estado. **Exportar** (`.doorman` ou JSON) e **Importar** (`.doorman`, tnsnames.ora ou JSON) são
   menus. **Selecionar**: caixa em cada cartão e ações em massa (testar até 4 ao mesmo
   tempo, ativar por, desativar, exportar `.doorman` ou JSON, excluir com uma confirmação).
   **Editor** (página): Identificação (nome, descrição, instruções para a IA — texto livre de até 2000 caracteres, ambiente) · Servidor (tipo, fonte de dados
   com exemplo, banco no SQL Server, no PostgreSQL e no MySQL, usuário, senha — nunca reexibida, só "Trocar senha" —,
   autenticação do Windows no SQL Server, **Usar a wallet do Oracle** só no Oracle: esconde usuário e senha, grava os dois como nulos, exige apelido TNS encontrado e mostra o aviso de que qualquer programa do mesmo usuário do Windows usa a wallet; sem credencial na wallet, o teste mostra mensagem curta; **Usuário para gravar** opcional, sempre com usuário e senha, a senha pedida só depois de digitar o usuário e obrigatória sem senha salva; apagar o usuário apaga a senha ao salvar) · Regras (máx. linhas, timeout, pedidos por minuto,
   máx. linhas afetadas, aprovação para leitura, **Assistente permitido** (trocar o ambiente volta ao padrão dele), esquemas permitidos, tabelas bloqueadas, colunas
   mascaradas, **Mascarar pelo conteúdo**: CPF, CNPJ, e-mail e telefone, ligado por padrão em conexões novas de Produção) · botões **Testar conexão** (mostra a versão do servidor) e **Verificar
   privilégios** (lista o que o usuário pode gravar; com usuário para gravar, um trecho para cada usuário).

   **Máscara pelo conteúdo** (`ContentMasker`, no `ColumnMasker.Apply`, depois da máscara por nome): vale em todo resultado com linhas que vai para a IA. CPF e CNPJ só com dígitos verificadores válidos (formatados ou só dígitos; dígitos todos iguais não valem); textos são varridos e o trecho achado é trocado, número inteiro (`long`, `decimal` sem fração...) é conferido inteiro, completado com zeros à esquerda a partir de 9 dígitos (CPF) ou 12 (CNPJ). Telefone só com sinal de formatação: `+55`, DDD entre parênteses, `DD 9XXXX-XXXX` ou `9XXXX-XXXX`; dígitos soltos nunca. Os dígitos viram `*` e a pontuação fica (`***.***.***-**`); e-mail vira `***@***`. Colunas com valor mascarado pelo conteúdo entram em `maskedColumns`.
5. **Permissões** — escolha da conexão no topo (com selo do ambiente); cartão fixo "Leitura —
   sempre permitida"; cartão **Pedir aprovação acima de N linhas estimadas** (chave, limite e **Se a estimativa falhar**); um cartão por permissão da seção 7 com descrição, **Permitir** e **Pedir
   aprovação**; cartão **Mostrar prévia antes de aprovar** (liga a prévia das alterações; avisa que
   as linhas ficam travadas até a resposta); avisos de DDL, código e Produção sem aprovação; botões "Copiar de outra conexão" e
   "Bloquear tudo"; lembrete sobre o usuário do banco com o resultado da última verificação.
6. **Clientes de IA** — cartões com nome, tipo, início do token, chave Ativo, último uso,
   conexões permitidas. "Novo cliente": nome, tipo (Claude Code, Claude Desktop, Cursor,
   VS Code, Codex CLI, Gemini CLI, Outro), conexões (todas ou escolhidas). Depois de criar:
   token (uma vez só) e a configuração pronta do tipo escolhido, com botão Copiar. Ações: gerar
   novo token, desativar, excluir. Aviso no topo se "Exigir token" estiver desligado.
6a. **Consultas salvas** — cartões com nome (identificador), selo da conexão e do ambiente, descrição, início do SQL, parâmetros e o selo
   "Sem aprovação" quando a dispensa está valendo. "Nova consulta" (desligado até existir uma conexão): nome, descrição, conexão, SQL (`:nome` no
   Oracle, `@nome` nos demais), parâmetros (nome, tipo Texto/Número/Data, obrigatório, valor padrão) e **Dispensar aprovação**. O editor recusa
   parâmetro usado no SQL e não declarado, nome repetido e valor padrão do tipo errado; mudar o SQL ou a conexão com a dispensa ligada
   desliga a chave. Ações: editar, excluir. Cada gravação registra o evento `SavedQueryChanged`.
7. **Em uso** — aprovações pendentes (SQL, contagem regressiva, Aprovar/Negar e, quando cabe, Aprovar e liberar
   parecidas); **Liberações** ativas (cliente, conexão, operações, objetos, tempo restante, Revogar; a seção só aparece
   com alguma); consultas em execução (tempo correndo, Cancelar); clientes conectados (desde quando, quantos pedidos). Um pedido
   que espera a resposta da prévia de gravação aparece só como aprovação pendente, nunca também em execução.
8. **Aprovação** — janela (`ContentDialog`): "Uma IA quer executar isto", cliente, conexão com
   selo, operações, SQL formatado, contagem regressiva, **Aprovar** / **Negar** e, quando o pedido pode ser liberado,
   o botão **Aprovar e liberar parecidas por 10 min** ao lado da contagem (seção 7). Com o app em
   segundo plano, notificação do Windows que abre a janela ao clicar. Leitura estimada mostra "Estimativa: N linhas" nos três lugares; se a pergunta é só porque a estimativa falhou, "A estimativa de linhas falhou". Sem resposta no prazo
   (padrão 2 min): negado. Com a prévia ligada, mostra em destaque "Vai alterar N linhas" (as
   instruções já rodaram e esperam a resposta); a mesma linha aparece no cartão de **Em uso** e na
   notificação. Com amostra (seção 7), abaixo do SQL: tabelas **Antes** e **Depois** (só Antes no DELETE), em
   fonte monoespaçada, uma linha por registro (rola na horizontal, valores longos cortados com "…", NULL
   escrito), e "Primeiras 5 de N linhas" quando a instrução alterou mais; o cartão de **Em uso** mostra o mesmo;
   a notificação, não.
8a. **Console** — só do dono, na interface; nunca pelo MCP. Seletor de conexão (todas as salvas, ativas ou não) com
   o selo do ambiente e o tipo; faixa vermelha em produção. Um WebView2 mostra a página local `Web\Console` (copiada
   para a saída e para o MSI), servida em `https://console.doorman/` por `SetVirtualHostNameToFolderMapping`, com
   dados do navegador em `<pasta de dados>\WebView2`, CSP sem rede, navegação, janelas novas, downloads e permissões
   recusados, sem objetos do host, ferramentas de desenvolvedor só no Debug e menu de contexto com recortar, copiar,
   colar e selecionar tudo. Sem o WebView2 Runtime, a tela diz isso. A página e o app só conversam pela ponte
   (`ConsoleBridge`): JSON `{"v": 1, "type", "id"?, "payload"}`, tipos fechados e conferidos dos dois lados; a página
   nunca recebe endereço, usuário, senha ou token (da conexão, só nome, tipo e ambiente).
   **`ConsoleService`** (Gateway): cofre desbloqueado é a única trava das IAs que vale (pausa, "Ativa", permissões,
   esquemas, tabelas bloqueadas, aprovações e limite de pedidos não se aplicam). O analisador do dialeto da conexão
   decide: só leituras simples → usuário principal em transação somente leitura; qualquer outra coisa (inclusive o
   que o analisador recusaria mas o provedor roda) → gravação numa transação, com o usuário de gravação se houver.
   Sem instrução reconhecida → `ParseError`; `COMMIT`/`ROLLBACK`/`SET`... → `StatementNotAllowed` (a
   mensagem aponta os botões do modo Manual). Gravação em conexão de **produção** só roda depois do "sim" do confirmador (diálogo com o
   SQL); "não" não roda nada (`Denied`/`ApprovalDenied`). Limites das Configurações → Console (padrão 1.000 linhas e
   60 s), sem limite de linhas afetadas. Máscara por coluna e por conteúdo como para as IAs, menos as colunas
   reveladas (`RevealedColumns`; cada **Revelar** vai para o histórico com `console_reveal` e só o nome da coluna).
   Histórico: cliente "Você (Console)", `origin = Console`, ferramenta `console`, SQL e erro cifrados, sem valores;
   o aviso de pedido bloqueado ignora o Console.
   **Editor (4.1)**: Monaco 0.58 empacotado em `Web\Console\vendor\monaco` (só o editor, SQL e textos pt-BR; licenças
   em `THIRD-PARTY-NOTICES.md`, que vai junto do `Doorman.exe` e no MSI); CSP com `style-src 'unsafe-inline'`, fonte
   `data:` e worker do próprio endereço. Tema segue o app; realce por dialeto (SQL Server, PostgreSQL, MySQL, e SQL genérico
   com as palavras do Oracle). Abas de arquivos `.sql` (Novo, Abrir, Salvar, Salvar como; mantém a codificação e o
   BOM do arquivo; "•" marca alteração não salva; fechar pergunta Salvar/Não salvar/Cancelar). As abas voltam ao
   reabrir o Console e o app: `<pasta de dados>\console\session.json` (fora do cofre) guarda a lista de arquivos, a
   aba ativa, a conexão e o texto dos scripts não salvos. **F5** executa tudo, **Ctrl+Enter** a instrução sob o cursor
   (ou a seleção), cortada pelo divisor do analisador do dialeto; **Cancelar** cancela o comando no banco; Executar
   fica desligado enquanto roda. Parâmetros `:nome`/`@nome` (o mesmo scanner das consultas salvas; variáveis de
   `DECLARE` e `:NEW`/`:OLD` de gatilho ficam de fora) pedem tipo e valor (ou Nulo) num diálogo e vão sempre como
   parâmetros; os valores ficam só na memória enquanto o app roda. Resultados: uma aba por conjunto, grade virtual
   somente leitura (100 mil linhas), linhas enviadas em partes de até 64K (`result-begin`/`result-columns`/
   `result-rows`/`result-end`); **Buscar mais** roda a mesma leitura com o limite somado de mais uma página;
   exportar CSV (`;`, valores como na tela) e JSON (tipos e datas ISO); copiar como texto (seleção ou tudo).
   **Mensagens**: hora, linhas afetadas, tempo e erros do banco, com a linha marcada no editor. **Plano**: o explain
   existente, como usuário principal (`console_explain` no histórico). **Formatar SQL** (Shift+Alt+F): só muda
   espaços e quebras (cláusulas em linhas próprias, subconsultas recuadas), confere os tokens e desiste se mudar
   algo. **Salvar como consulta** abre o editor de consultas salvas preenchido; nas consultas salvas, **Abrir no
   Console** abre uma aba com o SQL e a conexão.
   **Grade (4.2)**: a grade edita quando o resultado vem de uma tabela só — `SelectSourceReader` (SqlAnalysis) exige
   um SELECT sem JOIN, vírgula no FROM, subconsulta/função no FROM, objeto remoto, WITH, GROUP BY/HAVING, DISTINCT,
   UNION/INTERSECT/EXCEPT/MINUS, agregação ou função de janela — e `ConsoleService.PrepareEditAsync` confere, como
   usuário principal e sem registrar no histórico, que é tabela (não view), tem chave primária e a chave inteira está
   nas colunas (pelo nome, com `*` expandido; apelido de outra coluna ou expressão não conta), sem máscara e de tipo
   exato. Fora disso a grade fica somente leitura com o motivo curto. Não editáveis: LOB/texto longo, binário,
   rowversion, calculadas, identidade (o banco preenche no INSERT), tipos sem mapeamento e colunas mascaradas
   (identidade e calculadas vêm de `sys.columns`/`all_tab_cols`/`pg_attribute`). Alterar célula, **Incluir linha**
   e **Excluir linha** ficam pendentes e marcados; Enter/F2/digitar edita, **Definir NULL** (Ctrl+0) grava NULL
   explícito; números e datas em pt-BR, conferidos antes de salvar (o erro marca a célula). **Revisar e salvar**
   mostra o SQL (`DELETE`, depois `UPDATE` só das colunas alteradas, depois `INSERT` só das preenchidas; `WHERE` pela
   chave; nomes entre `[]`/`""`; valores sempre parâmetros, chaves tiradas do resultado guardado no app, nunca da
   página); **Descartar** limpa. Salvar roda numa transação pelo `ConsoleService`, com o usuário de escrita se
   houver, depois da confirmação de produção (4.0); cada instrução tem de afetar exatamente 1 linha, senão tudo volta
   e a linha é marcada. Depois de salvar, a mesma leitura roda de novo (mesmos parâmetros, ao menos as linhas que
   havia), para mostrar identidade, padrões e gatilhos. **Revelar** (cabeçalho da coluna mascarada) pede confirmação,
   registra pelo `RecordReveal` e relê com a coluna aberta naquela aba; a chave mascarada só edita depois. **Copiar
   como INSERT** (seleção ou tudo) usa literais, sem colunas geradas, mascaradas, LOB ou binárias. Mensagens da
   ponte: `result-edit`, `edit-invalid`, `edit-saved` (app → página); `edit-save` (em partes, com token), `reveal`,
   `copy-insert` (página → app).
   **Transações (4.3)**: seletor **Automático** (padrão ao abrir a tela: cada execução grava) ou **Manual**. Há no
   máximo uma transação aberta, para o Console inteiro (uma segunda poderia esperar para sempre pela primeira). No
   Manual, leituras antes da primeira gravação rodam como no Automático (usuário principal, somente leitura). A
   primeira gravação (inclusive salvar a grade) abre a transação, com o usuário de gravação se houver; daí em diante
   tudo nessa conexão, leituras também, roda nela com esse usuário, e as Mensagens dizem isso. A estrutura para editar
   a grade e o **Plano** continuam em conexão própria, como usuário principal; com DDL pendente são recusados. Gravar
   em outra conexão com a transação aberta: recusado. **Commit** e **Rollback** só ficam ligados com transação aberta,
   com o tempo ao lado; aos 5 min (`LongTransactionAfter`), aviso. Em produção cada gravação confirma antes de rodar;
   o Commit não pergunta. Cada execução roda depois de um savepoint: erro, cancelamento ou grade que não afetou
   exatamente 1 linha desfaz só ela. Estado incerto (conexão caiu, código que encerrou a transação) nunca grava: tudo
   é desfeito e a tela mostra que acabou. SQL Server: `XACT_ABORT OFF`; transação condenada (3998) acaba. PostgreSQL: o
   savepoint tira a transação do estado abortado. Oracle: DDL faz commit, então roda sozinha e, com transação aberta,
   só depois de "Commit e executar" (commit explícito e DDL à parte). MySQL: DDL como no Oracle; deadlock ou
   procedure com commit leva o savepoint junto, e a falta dele encerra a transação como resultado desconhecido (nunca
   "desfeita"); espera por trava esgotada desfaz só a execução. Com `autocommit` desligado, o que rodou depois do fim é
   desfeito. Trocar de conexão ou voltar ao Automático,
   fechar a aba que participou, sair da tela, fechar ou esconder a janela, atualizar e bloquear o cofre perguntam
   Commit/Rollback/Cancelar. Bloqueio do cofre sem resposta em 30 s (`AnswerTimeout`): Rollback; no automático não há
   Cancelar. Queda do app: o banco desfaz. Histórico: `console_commit` e `console_rollback`, sem SQL nem valores. Um
   banco novo entra implementando `ITransactionalDatabaseProvider` (Core) com um `TransactionDialect` (Providers).
   **Autocomplete (4.4)**: `ConsoleCatalog` (Gateway) guarda por conexão os nomes de tabelas, views, sinônimos,
   procedures, funções e esquemas, e as colunas, chaves primárias e estrangeiras das tabelas que o texto cita. Nunca
   valores (a coluna mascarada mostra só o nome); só em memória, até 5 conexões, apagado ao bloquear o cofre. A carga
   começa ao abrir o editor ou trocar de conexão, em segundo plano, somente leitura, como usuário principal e em
   conexão própria, nunca na transação manual; com DDL pendente nela, espera o fim. Primeiro os nomes dos esquemas em
   uso, depois os dos outros (20 mil por leitura; esquema citado que não coube é lido à parte); colunas em lotes de 20
   tabelas, no máximo 2 leituras ao mesmo tempo, 15 s cada. Falha vira uma linha em Mensagens e não se repete sozinha,
   para não travar o usuário no banco. **Recarregar estrutura** lê de novo; DDL executada no Console também. Essas
   leituras não vão para o histórico. **Sugestões** (`SqlCompletion`, sem banco): tabelas e views onde se espera uma;
   colunas por apelido, tabela, CTE e subconsulta quando a lista é certa; `ON` pelas chaves estrangeiras; esquemas;
   palavras-chave e funções do banco; trechos `sel` e `upd`. Aspas, colchetes ou crases só quando o nome precisa. Nada
   dentro de texto e comentário. No MySQL e MariaDB o esquema é o banco: primeiro os nomes do banco atual, depois os dos
   outros; também `UPDATE` e `DELETE` de várias tabelas, `INSERT ... ON DUPLICATE KEY UPDATE`, `REPLACE` e `CALL` (só
   procedures), e o `sel` termina em `LIMIT`; de `ENUM` e `SET` só o tipo, nunca os valores. **Marcas** (`SqlDiagnostics`), depois de uma pausa: texto, nome, comentário ou parêntese sem
   fechar, parêntese a mais, caractere inválido e tabela inexistente. A tabela só é marcada quando o esquema está
   completo e o próprio banco, perguntado pelo nome, confirma; CTE, temporária, sinônimo, objeto remoto, visão de
   sistema e tabela criada no mesmo texto não contam (no MySQL, nem texto com `CALL`, que pode criar temporária, nem com comentário
   executável, dica do otimizador ou `:=`, que o analisador não lê), nem gravações quando há usuário de escrita, nem nada
   numa transação aberta com ele. O nome sob o cursor
   espera. As marcas nunca impedem executar e são outras que não a do erro da execução. Mensagens da ponte: `complete`
   (página → app); `completions`, `problems` (app → página), com o id do pedido ou do texto, para descartar resposta
   velha. Um banco novo entra com um `SqlVocabulary` (SqlAnalysis) e um `ConsoleCatalogQueries` (Gateway).
9. **Histórico** — abas **Consultas** (filtros de período, conexão, cliente, situação e texto;
   lista; painel de detalhe com SQL, situação, motivo traduzido, erro, colunas mascaradas, copiar
   SQL; exportar CSV; "carregar mais") e **Eventos** (o que foi feito no app, com filtro).
10. **Configurações** — Servidor MCP (porta, iniciar com o app, exigir token, situação, reiniciar)
    · Segurança (pedir senha mestra ao abrir + aviso, criar/trocar senha mestra, bloqueio
    automático: nunca/5/15/30/60 min, bloquear com o Windows, bloquear agora) · Aprovações
    (prazo: 1/2/5 min) · Console (máximo de linhas e tempo máximo) · Assistente (abaixo) · Histórico (retenção: 30/90/180/365 dias/sempre, limpar) · Aparência
    (tema) · Inicialização (iniciar com o Windows, iniciar minimizado, fechar vai para a bandeja)
    · Atualizações (versão atual, procurar automaticamente, procurar agora) · Sobre (versão, pasta de dados com botão para abri-la, Backup (backup completo, substituir tudo por um backup, backup automático: seção 19),
    abrir pasta de logs).

**Assistente de IA (configuração)** — do dono, desligado por padrão, fora do MCP. Provedor (Anthropic ou compatível
com OpenAI: OpenAI, Azure, Ollama, LM Studio), endereço (`https`; `http` só neste computador), modelo principal
(`claude-sonnet-5-5`) e rápido (`claude-haiku-5-5`) em texto livre com sugestões, chave, limite de chamadas por dia
(padrão 200, dia local) com contador, **Enviar amostra de resultados** (desligado) e **Testar** (uma chamada real com
texto fixo, sem conexão; conta no limite e funciona com o assistente desligado).

- **Chave**: cifrada pelo cofre junto com o provedor e o servidor para o qual foi digitada; com outro endereço ela não
  é usada. Nunca é mostrada, nem vai para log. Apagar o cofre apaga a chave.
- **O que vai**: SQL, dialeto e estrutura das tabelas citadas (nomes, tipos, chaves), até 20 tabelas; a mensagem ou o
  plano do banco quando a tarefa pede; amostra (10 linhas) só com a opção ligada, sempre com as máscaras da conexão,
  as padrão e todas as de conteúdo. A tela pode mostrar o texto exato antes (`PrepareAsync`), e é ele que vai
  (`SendAsync`).
- **O que não vai**: nome, endereço, usuários e senhas da conexão, comentários das tabelas, tabelas bloqueadas ou de
  esquema não permitido (nem a amostra que possa vir delas) e credenciais escritas no SQL. Exceção: o código do SQL
  (fora dos comentários) e `NOME.OBJETO` no pedido ficam como o dono escreveu, mesmo que o nome seja igual ao usuário,
  ao apelido TNS ou a um servidor de uma palavra só (quase sempre é um esquema ou uma tabela).
- **Recusa** com o cofre bloqueado, o assistente desligado, a conexão sem permissão ou o limite do dia atingido, antes
  de ler o banco ou enviar algo; nada disso entra no histórico.
- Uma tentativa por chamada, sem repetição automática nem redirecionamento. Toda chamada enviada conta, mesmo com erro.
- **Histórico**: provedor, modelo, tamanhos e custo estimado (só com preço conhecido); nunca o conteúdo. A resposta é
  texto: a biblioteca nunca a executa.

Os motivos (`BlockReason`), situações (`RequestOutcome`) e eventos (`AppEventType`) são
traduzidos na interface pelo `.resw` (chave = nome do enum). O código não monta frases em
português.

## 12. Bandeja, notificações e inicialização

- **Bandeja** (`H.NotifyIcon.WinUI`): ícone verde (ativo), amarelo (pausado ou aprovação
  pendente), cinza (bloqueado). Menu: Abrir, **Conexões** (cada conexão: Ativar 1 h / 4 h / até o fim
  do dia / Desativar), Pausar/Retomar, Bloquear, Sair. Com o cofre bloqueado, Conexões e Pausar ficam
  desligados e aparece **Desbloquear**. Fechar a janela manda para a bandeja (configurável).
- **Notificações** (`AppNotificationManager`): aprovação pendente (Aprovar, Negar e, quando cabe, Liberar parecidas);
  opcionalmente, pedido bloqueado.
- **Instância única por pasta de dados** (`AppInstance.FindOrRegisterForKey`): abrir de novo traz a
  janela; outra pasta (`--data-dir`) é outra instância. `--port <n>` troca a porta do MCP só naquela
  execução, sem gravar.
- **Iniciar com o Windows:** valor em `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` com
  `--minimized`.
- **Pasta de dados:** a do executável; `--data-dir <pasta>` ou `DOORMAN_DATA_DIR` para
  desenvolvimento. Se não der para gravar, mensagem e saída.
- **Atualização automática:** só na cópia instalada pelo MSI (`%LOCALAPPDATA%\Programs\Doorman`) e
  compilada pela CI com `DoormanRepository`; em build local ou cópia solta fica desativada, com aviso
  em Configurações. Consulta `releases/latest` do GitHub 30 s depois de abrir e a cada 24 h. Achando
  versão maior com `Doorman-<versão>.msi` e `.msi.sha256`, mostra a barra "Versão X disponível";
  "Atualizar" mostra as notas, baixa por HTTPS (só GitHub), confere o SHA-256, fecha o Doorman, roda
  `msiexec /i /passive /norestart` e reabre. Hash diferente descarta o arquivo.

## 13. Logs técnicos

Serilog em `<pasta de dados>\logs\doorman-AAAAMMDD.log`, 14 arquivos. Nunca registrar SQL,
senhas, tokens ou resultados — só eventos técnicos e erros.

## 14. Testes

- **Unitários (xUnit)**:
  - Security: cifrar/decifrar, senha errada, troca de senha, liga/desliga DPAPI, dado adulterado,
    tokens.
  - SqlAnalysis: tabela grande de casos dos dois dialetos (comentários e textos com palavras-chave,
    `q'[...]'`, CTE + DML, `SELECT INTO`, `FOR UPDATE`, dicas, database link, 4 partes,
    `OPENQUERY`, várias instruções, blocos PL/SQL com `;` dentro, `/`, `GO`, controle de transação).
  - Storage: CRUD, migrações, filtros e paginação do histórico, estatísticas, limpeza.
  - Gateway: cada passo do pipeline com provedor falso, aprovação (aprova/nega/expira), máscara,
    corte, limite de linhas afetadas, histórico cifrado.
  - Mcp: 401 sem token/token ruim/cliente desativado, 403 por `Origin`, formato das respostas.
- **Ponta a ponta local:** subir o app e chamar o MCP por HTTP (`initialize`, `tools/list`,
  recusas por cofre bloqueado, pausa, conexão inexistente).
- **Com banco real:** só você, pelo roteiro da seção 17 (este ambiente não usa credenciais de banco).

## 15. Fases e divisão do trabalho

| Fase | Quem | Entrega |
|---|---|---|
| 0 | Opus (revisor) | Solução, projetos, pacotes, contratos do `Doorman.Core`, app WinUI mínimo compilando. |
| 1 | 6 agentes Haiku em paralelo | Security, SqlAnalysis, Storage, Providers, Gateway, Mcp — cada um com testes. |
| R1 | Opus | Revisão do código e dos testes, correções. Foco: SqlAnalysis, cofre, pipeline, autenticação. |
| 2 | Opus | Composição no App (DI, dados, cofre, servidor), teste ponta a ponta do MCP. |
| 3 | Haiku, em sequência (mesmo projeto) | UI-A: casca, assistente, desbloqueio, Configurações, bandeja, ícones. UI-B: Conexões, Permissões, Clientes. UI-C: Painel, Em uso, Aprovação, Histórico. |
| R3 | Opus | Revisão das telas, rodar o app. |
| 4 | Haiku | `Doorman.Bridge`, `publish.ps1`, `README.md` em pt-BR. |
| RF | Opus | Revisão final e roteiro de testes para você. |

Regras para os agentes: cada um só mexe nos arquivos do seu projeto; compila com
`--artifacts-path` próprio para não brigar com os outros; não altera `Doorman.Core` (se precisar,
descreve no relatório); não faz commit.

## 16. Riscos e limites

- **A análise de SQL é melhor esforço.** O que realmente impede escrita é o usuário do banco.
- **A máscara olha o nome da coluna no resultado.** `SELECT CPF AS X` passa. Em produção, use
  views mascaradas.
- **Executar código** e **DDL** escapam das garantias de transação.
- **Sem senha mestra**, qualquer programa com o seu usuário do Windows decifra as senhas.
- **Wallet do Oracle:** o Doorman não guarda senha, mas a wallet fica numa pasta que qualquer programa com o seu usuário do Windows lê e usa — inclusive o terminal de uma IA. Use um usuário de banco só de leitura na wallet. Comportamento ainda não confirmado em banco real.
- **Aprovação demorada** pode estourar o tempo limite de ferramenta da IA.
- **Tamanho:** WinUI 3 + ASP.NET Core *self-contained* dá uma pasta grande (~150–250 MB).
- **Oracle `SET TRANSACTION READ ONLY` com ODP.NET** precisa ser confirmado no teste real.

## 17. Roteiro de testes com banco real (você)

1. Criar no banco um usuário só de leitura (ou usar um existente) e cadastrar a conexão.
2. Testar conexão e Verificar privilégios.
3. Cadastrar o cliente Claude Code e colar a configuração.
4. Pedir à IA para listar conexões, tabelas, descrever uma tabela e fazer um SELECT.
5. Pedir um UPDATE: deve ser recusado com o motivo.
6. Liberar UPDATE com aprovação: aprovar uma vez, negar outra, deixar expirar.
7. Conferir máscara de CPF, corte de linhas e o histórico.
8. Pausar, bloquear e desativar a conexão: a IA deve receber o motivo certo.
9. Trocar para "sem senha mestra", fechar e abrir; voltar.
10. Exportar conexões para um `.doorman` (com e sem senhas) e importar em outra pasta de dados.

## 19. Compartilhar conexões (e backup)

**Backup completo** (Configurações → Backup → Fazer backup completo): arquivo `.doorman` com
`format: "doorman-backup"`, `version: 1`, **sempre** protegido por senha do arquivo (duas vezes, mínimo 8;
PBKDF2-SHA256 600.000 + AES-256-GCM, como o `.doorman` de conexões). Só o cabeçalho é legível
(`format`, `version`, `protection {kdf, iterations, salt, check}`); o corpo inteiro (`data`) é um bloco
AES-GCM com conexões (com senhas, inclusive a de gravação), clientes de IA (hash e prefixo do token, conexões
permitidas, somente leitura, ativo), consultas salvas, configurações e a chave do assistente. Ids são mantidos. Fora: histórico,
eventos e `ConfigTargets`. Senha errada → "senha incorreta"; corpo alterado → arquivo inválido.

**Restaurar**: na primeira execução (**Restaurar de um backup**, num cofre vazio) ou em Configurações
(**Substituir tudo por um backup**, com confirmação digitada). Troca conexões, clientes, consultas salvas e
configurações **numa transação**; senhas e SQL são cifrados de novo com a chave do cofre atual; os hashes de
token ficam como estavam (as IAs seguem com os mesmos tokens); as conexões voltam **desativadas**. Um backup sem
chave do assistente mantém a atual.

**Backup automático** (Configurações → Backup): uma cópia por dia (dia local; ao abrir e a cada hora) pela API de
backup online do SQLite, em `doorman-AAAAMMDD-HHmm.db`, guardando as últimas N (padrão 7); só arquivos com esse nome
são apagados. Falha: evento `AutoBackupFailed` e barra de erro no topo. A cópia abre com a senha mestra; sem senha
mestra, só no mesmo usuário do Windows. Para voltar uma cópia: fechar o Doorman e trocar o `doorman.db`.

**Compartilhar conexões** é o recurso para mandar conexões a um colega ou outro computador:

| | Compartilhar conexões |
|---|---|
| Onde | Tela Conexões: botões **Exportar** e **Importar** |
| Arquivo | `.doorman` (JSON legível) |
| Conteúdo | Conexões escolhidas: definição, regras e permissões; senhas **opcionais** |
| Senhas | Só se marcar "Incluir senhas": protegidas por uma **senha do arquivo** (PBKDF2-SHA256 600.000 + AES-256-GCM), que você passa ao colega por outro canal |
| Nunca vai junto | Histórico, eventos, clientes de IA/tokens, configurações, estado local (ativa, último uso) |

Formato do `.doorman`:

```json
{ "format": "doorman-connections", "version": 1, "exportedAt": "2026-11-27T12:00:00Z",
  "protection": { "kdf": "PBKDF2-SHA256", "iterations": 600000, "salt": "<base64>", "check": "<base64>" },
  "connections": [ { "name": "VENDAS_DEV", "description": "...", "kind": "Oracle", "environment": "Development",
      "dataSource": "...", "database": null, "username": "IA_LEITURA", "useWindowsAuthentication": false,
      "rules": { ... }, "permissions": { "Insert": { "isAllowed": true, "requiresApproval": true } },
      "password": "<base64 AES-GCM ou null>" } ] }
```

`protection` é `null` quando as senhas não foram incluídas. `check` é um texto conhecido cifrado, para dizer
"senha do arquivo incorreta" antes de tentar as senhas.

**Importar:** escolher o arquivo → pedir a senha do arquivo, se houver → lista com o que vem (nome, tipo,
ambiente, permissões de escrita em destaque) para marcar o que importar → conflito de nome: **renomear**
(padrão, "<nome> (2)"), **substituir** ou **pular**. As conexões importadas entram **desativadas**; as
senhas são recifradas com o cofre local. Evento `ConnectionCreated` para cada uma.

**Exportar JSON** (Conexões → Exportar → JSON): arquivo `.json` legível por outras ferramentas, indentado, nada
cifrado. Conexões escolhidas (ou as selecionadas, pela ação em massa) com regras, permissões, instruções e consultas
salvas; **opcionalmente** clientes de IA (sem hash nem prefixo do token, sem arquivos de configuração) e configurações.
Nunca vão: senha cifrada pelo cofre, chave do assistente (nem com senhas), estado local (ativa, último uso), aprovação das consultas, histórico e eventos.

```json
{ "format": "doorman-json", "version": 1, "exportedAt": "2026-12-14T12:00:00Z",
  "connections": [ { "id": "<guid>", "name": "VENDAS_DEV", "description": "...", "aiInstructions": "...",
      "kind": "Oracle", "environment": "Development", "dataSource": "...", "database": null, "tnsAlias": null,
      "extraOptions": "", "username": "IA_LEITURA", "writeUsername": null, "useWindowsAuthentication": false,
      "useWallet": false, "rules": { ... }, "permissions": { ... },
      "savedQueries": [ { "name": "pedidos", "description": "", "sql": "SELECT ...",
          "parameters": [ { "name": "dia", "type": "Date", "required": true, "defaultValue": null } ] } ],
      "password": "<só com senhas>", "writePassword": "<só com senhas>" } ],
  "clients": [ { "name": "...", "kind": "ClaudeCode", "isEnabled": true, "readOnly": false,
      "allowedConnectionIds": [ "<id de connections[]>" ], "createdAt": "...", "lastSeenAt": null } ],
  "settings": { "port": 7410, ... } }
```

`clients` e `settings` só existem quando marcados. **Sem senhas (padrão), a chave `password` não existe no arquivo.**
O `id` da conexão só liga `allowedConnectionIds` dos clientes.

**Incluir senhas em texto aberto** (caixa desligada por padrão; só pela interface, nunca por MCP, linha de comando
ou argumento): aviso vermelho "qualquer programa no seu usuário do Windows, inclusive uma IA, consegue ler o
arquivo"; pede a **senha mestra de novo** (`VerifyMasterPassword`, errada mantém o diálogo aberto); sem senha mestra,
pede para digitar SENHAS e diz que essa trava é fraca. Só depois disso as senhas são decifradas (o
`PlaintextAccessGuard` emite uma autorização de uso único que o `JsonExporter` exige). Evento `PlaintextExported`
com quantas conexões e o nome do arquivo (sem senhas: `BackupExported`, "JSON sem senhas").

**Importar JSON** (Conexões → Importar → JSON): mesma lista e mesmas regras do `.doorman` (só tipos com provider,
conflito de nome renomear/substituir/pular, conexões **desativadas**); senhas presentes são cifradas na hora pelo
cofre; as consultas salvas da conexão entram **sem aprovação** (o arquivo é editável) e, se o nome já existir, com
`_2`, `_3`... (substituir uma conexão substitui as consultas dela de mesmo nome). Clientes e configurações do arquivo
são ignorados (clientes precisam de token novo).

**Copiar senha** (menu "…" do cartão; não aparece com wallet, autenticação do Windows ou sem senha salva): pede a
senha mestra de novo (sem ela, confirmação simples); copia com `IsAllowedInHistory = false` e `IsRoamable = false`,
sem `Flush` (não sobrevive ao app); depois de 30 s limpa a área de transferência **só se ainda tiver o mesmo
conteúdo** (guarda só o SHA-256 dela); nova cópia reinicia os 30 s. Evento `PasswordCopied` com o nome da conexão.
Com usuário para gravar e senha salva, o menu traz também **Copiar senha de gravação** (aparece mesmo com wallet ou
autenticação do Windows no usuário principal), com as mesmas travas; o evento leva "conexão (usuário)".

**Importar do tnsnames.ora:** o menu Importar traz a origem (arquivo `.doorman`, tnsnames.ora ou JSON). A lista traz
os apelidos de todos os `tnsnames.ora` achados (vários apelidos por entrada, `IFILE` relativo com proteção contra
ciclo e profundidade 5, comentários, vários endereços como "+N"), com host/porta/serviço e pasta, e marca os já
cadastrados (`DataSource` ou `TnsAlias` iguais, ou o mesmo descriptor). Escolha múltipla, ambiente (padrão
Desenvolvimento) e **Gravar o endereço completo**. Cria conexões Oracle desativadas e sem senha. `--tns-root <pasta>`
troca as pastas procuradas pela pasta e suas subpastas (testes e prints; fixtures em `tests/fixtures/tnsnames/`).

**Não depender do tnsnames (editor Oracle):** com `DataSource` igual a um apelido encontrado, **Gravar endereço
completo** grava o descriptor em `DataSource` e o apelido em `TnsAlias`; com `TnsAlias`, a linha "Copiado de X" traz
**Atualizar do tnsnames** e **Voltar ao apelido**. Com wallet o botão fica desligado (a wallet é achada pela pasta
do tnsnames). **Colar string de conexão** lê a área de transferência (EZConnect, descriptor, ADO.NET, JDBC Oracle,
SQL Server, PostgreSQL e MySQL, URI `postgresql://`, `mysql://` e `mariadb://`, e a forma `host=... dbname=...` do libpq), detecta o tipo e preenche o formulário; a senha vai direto à caixa de senha e as opções sem campo vão
para `ExtraOptions`, que os providers aplicam (chaves de usuário, senha e endereço são recusadas).

## 18. Fora da primeira versão

Legenda dos campos vinda de um dicionário de dados no `describe_table`; desbloqueio com Windows Hello; acesso pela rede (o Doorman só escuta em
`127.0.0.1`).
