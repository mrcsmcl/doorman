# Doorman — Roteiro das versões 0.3 a 0.5

> Documento de execução. Quem implementar (pessoa ou modelo) lê antes o [AGENTS.md](../AGENTS.md) e o
> [PLAN.md](PLAN.md). Cada fase diz o que fazer, em que branch, o que toca, como verificar e com que mensagem
> commitar. O roteiro da 0.2 (já lançada) está em [roadmap/0.2.md](roadmap/0.2.md).

## Decisões

| Tema | Decisão |
|---|---|
| Repositório | **Público** no GitHub. Nada interno no código, nos testes, nos dados de exemplo, nos prints ou nos docs. |
| Branches | `main` = só versões lançadas (tag `vX.Y.Z`). `development` = integração. Trabalho em `feature/<nome>` a partir de `development`. |
| Merge | `feature/*` → `development` com `--no-ff` depois da revisão. Lançamento: `development` → `main` com `--no-ff` + tag. |
| Commits | Quem implementa **não commita**: deixa as mudanças no worktree e lista os arquivos. O revisor confere e commita localmente. Mensagem em pt-BR, **uma linha, sem corpo, sem coautor**. Push só pelo dono. |
| Versões | **0.3** importar, backup e conveniência · **0.4** controle fino · **0.5** projeto aberto. Cada versão começa com uma fase de contratos (revisor) e termina com lançamento. |
| Contratos | Só a fase X.0 de cada versão muda `Doorman.Core` e as migrações. Os contratos da 0.4 e da 0.5 são fechados na fase X.0 delas, sobre o código da versão anterior; aqui ficam só as áreas. |
| Senhas em texto aberto | Existe, a pedido do dono, com as travas da fase 3.3. Só pela interface; nunca por MCP, linha de comando ou argumento. |

## Pendente de decisão do dono

- **Release automática**: hoje a release sai quando a tag `vX.Y.Z` é enviada. Alternativa: o workflow cria a
  tag e a release quando `main` recebe uma versão do `Directory.Build.props` que ainda não tem tag.
- **Assinatura do MSI** (fase 5.5): comprar o certificado e escolher o fornecedor. Sem isso, a fase deixa o
  passo pronto e desligado.
- **winget** (fase 5.4): identificador do pacote e a primeira PR no repositório de manifestos, feita pelo dono.
- **README público** (fase 5.1): continua em pt-BR com um `README.en.md`, ou o inverso.

---

## Regras que valem para todas as fases

**Isolamento dos dados reais.** Duas funções novas leem e gravam fora da pasta de dados. Os agentes rodam
dentro de uma IA cuja própria configuração MCP fica nesses arquivos, então:

- Nunca ler, listar ou gravar o tnsnames real (`~\.oracle`, `TNS_ADMIN`, `ORACLE_HOME`) nem as configurações
  reais das IAs (`~\.claude.json`, `%APPDATA%\Claude`, `~\.cursor`, `%APPDATA%\Code\User`, `~\.codex`,
  `~\.gemini`). Nem para "só conferir".
- A fase 3.1 cria `--tns-root <pasta>` (substitui as pastas procuradas) e a 3.4 cria
  `--client-config-root <pasta>` (substitui a pasta do usuário, `%APPDATA%` e `%LOCALAPPDATA%`; com ela, nenhum
  programa externo é chamado). Testes injetam as pastas; testes manuais usam as flags com pastas em
  `C:\Temp\doorman-<fase>`.
- Prints só com `--dev-seed` e arquivos fictícios. Nada de nome de banco, host ou usuário real.
- Doorman de teste sempre com `--data-dir` e `--port` próprios (7495–7499, um por agente).

**Formatos de arquivo.** `.doorman`, backup completo e JSON têm `format` e `version`. Leitores ignoram campo
desconhecido; escritores nunca perdem campo. Um teste por reflexão passa **toda** propriedade de
`ConnectionProfile`, `ConnectionRules` e `AiClient` por ida e volta em cada formato e falha quando alguém
acrescenta um campo e esquece um formato (a 0.4 acrescenta vários).

**Segurança.** Toda chamada de IA passa pelo `QueryGateway` (regras de esquema, tabelas bloqueadas, cliente
somente leitura, limite de pedidos, histórico). Nenhum log de SQL, senha, token ou resultado. Senha em
memória só o tempo necessário.

---

# Versão 0.3 — Importar, backup e conveniência

| Fase | O quê | Branch | Toca em | Depende de |
|---|---|---|---|---|
| 3.0 | Contratos v3 e migração 3 | `feature/contratos-v3` | Core, Storage, Security (DTOs), fakes | — |
| 3.1 | Importar do tnsnames, gravar o endereço completo, colar string de conexão | `feature/importar-tnsnames` | Providers (leitor do tnsnames), App (Conexões, editor), DevSeeder | 3.0 |
| 3.2 | Backup completo, restaurar e backup automático | `feature/backup` | Security (formato), Storage (backup online), App (Configurações, assistente) | 3.0 |
| 3.3 | Exportar e importar JSON (com ou sem senhas) e Copiar senha | `feature/exportar-json` | Security, App (Conexões, editor) | 3.1, 3.2 |
| 3.4 | Configurar a IA com um clique e trocar o token | `feature/configurar-ia` | App (Clientes de IA, serviço novo de configuração) | 3.0 |
| 3.5 | `find_columns` e `get_source` | `feature/colunas-e-codigo` | Providers (metadados), Gateway, Mcp | 3.0 |
| 3.6 | Bandeja, busca nas Conexões, Testar todas, Painel e correção do Em uso | `feature/bandeja-e-telas` | App (bandeja, Conexões, Painel, Em uso), Storage (estatísticas) | 3.3 |
| 3.7 | Lançamento 0.3.0 | `main` | — | todas |

**Ordem**: 3.0 → onda A em paralelo (**3.1, 3.2, 3.4, 3.5**: arquivos diferentes; conflitos pequenos em
`AppServices.cs`, `DevSeeder.cs` e `PLAN.md` o revisor resolve no merge) → **3.3** → **3.6** → 3.7.
A 3.3 e a 3.6 são sequenciais porque mexem na tela Conexões junto com a 3.1.

## 3.0 — Contratos v3 (revisor, depois congelados)

**Core**

- `ConnectionProfile.TnsAlias` (`string?`): apelido de origem quando o endereço completo foi gravado em
  `DataSource`; `null` nos outros casos.
- `RunningQuery.State` (`RunningQueryState { Running, AwaitingApproval }`) e um método no `IActivityMonitor`
  para mudar o estado. O gateway marca `AwaitingApproval` durante a espera da prévia (3e da 0.2).
- `IVault.VerifyMasterPassword(string)` → `bool`: confere sem mudar o estado; `false` quando não há senha mestra.
- `AiClient.ConfigTargets` (`IReadOnlyList<ClientConfigTarget>`): arquivos de configuração que o Doorman
  gravou para o cliente. `ClientConfigTarget(Tool, FilePath, WrittenAt)`.
- `AppEventType`: `PlaintextExported`, `PasswordCopied`, `ClientConfigWritten`, `AutoBackupFailed` (+ chaves
  no `Enums.resw`). Backup completo e restauração usam os `BackupExported`/`BackupImported` existentes, com o
  tipo no `Subject`.
- `AppSettings` (JSON, sem coluna): `AutoBackupEnabled` (`false`), `AutoBackupFolder` (`string?`),
  `AutoBackupKeep` (`7`), `LastAutoBackupAt` (`DateTimeOffset?`).
- `IDatabaseProvider.FindColumnsAsync(profile, password, pattern, schema, limit, ct)` →
  `IReadOnlyList<ColumnMatch>` (`Schema`, `Table`, `Column`, `DataType`).
- `IDatabaseProvider.GetSourceAsync(profile, password, objectName, ct)` → `ObjectSource?` (`Schema`, `Name`,
  `Type`, `Lines`, `IsEncrypted`).
- `IQueryGateway.FindColumnsAsync(client, connection, pattern, schema, ct)` e
  `GetSourceAsync(client, connection, objectName, startLine, maxLines, ct)` → `GatewayResult<...>`.
- `HistoryStats`: `SlowestToday` (5 pedidos mais lentos) e `BlockedByClient` (contagem por cliente, hoje).
- `Packages.cs`: `FullBackup` (conexões com senha em memória, clientes, configurações), `IBackupService`
  (`Create(backup, filePassword)` / `Read(content, filePassword)`) e `IJsonExportService`
  (`Export(data, includePasswords)` / `Read(content)`).
- Implementações existentes ganham os membros lançando `NotSupportedException` até a fase deles; fakes atualizados.

**Migração 3 (SQLite)**

```sql
ALTER TABLE connections ADD COLUMN tns_alias TEXT NULL;
ALTER TABLE ai_clients ADD COLUMN config_targets TEXT NOT NULL DEFAULT '[]';
```

Teste: banco na versão 2 sobe para 3 sem perder dados. O teste de deriva entra aqui cobrindo o `.doorman`;
a 3.2 e a 3.3 acrescentam os formatos delas.

Commit: `Contratos v3 e migração 3`.

## 3.1 — Importar do tnsnames e não depender dele

**Leitor do tnsnames** (`Doorman.Providers`, evolui o `TnsLocator`): entradas com todos os apelidos
(`A, B = (...)`), descritor em uma linha, host(s), porta e `SERVICE_NAME`/`SID`; comentários `#`; `IFILE`
relativo à pasta do arquivo, com proteção contra ciclo e limite de profundidade; vários `ADDRESS` (mostra o
primeiro e "+N"). Pastas procuradas: as de hoje, ou só a de `--tns-root`.

**Importar**: Conexões → Importar vira menu (`.doorman`, **tnsnames.ora**, e JSON na 3.3). O diálogo lista os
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

**Dev**: `--tns-root`; `tests/fixtures/tnsnames/` com arquivos fictícios (multi-apelido, IFILE, comentários,
vários endereços, arquivo quebrado).

**Testes**: leitor (cada caso das fixtures), importação cria desativadas e não duplica, gravar/atualizar/voltar,
cada formato de string colada, senha colada nunca exposta no VM.

Commit: `Importação do tnsnames e string de conexão`.

## 3.2 — Backup completo, restaurar e backup automático

**Backup completo** (Configurações → Backup → **Fazer backup completo**): arquivo `.doorman` com
`format: "doorman-backup"`, `version: 1`, **sempre** protegido por senha do arquivo (digitada duas vezes;
mesma derivação e cifra do `.doorman` de hoje). Conteúdo: todas as conexões (com senha), clientes de IA
(nome, tipo, hash e prefixo do token, conexões permitidas, somente leitura, ativo) e configurações. Os
`ConfigTargets` e o histórico não vão (são da máquina). Como o token só existe como hash, **as IAs continuam
funcionando com os mesmos tokens** depois de restaurar.

**Restaurar**:

- No assistente da primeira execução: **Criar cofre novo** ou **Restaurar de um backup** (cofre vazio).
- Em Configurações: **Substituir tudo por um backup**, com confirmação digitada; apaga conexões, clientes e
  configurações atuais.
- As senhas são cifradas de novo com a chave do cofre atual. Conexões voltam **desativadas**.

**Backup automático** (Configurações → Backup): ligar, pasta, quantos guardar (padrão 7). Uma vez por dia
(ao abrir e por timer), cópia consistente pela **API de backup online do SQLite** (o banco está em WAL;
nunca copiar o arquivo) para `doorman-AAAAMMDD-HHmm.db`; apaga os mais antigos desse padrão naquela pasta.
Falha → `AutoBackupFailed` + InfoBar. Texto na tela: a cópia abre com a senha mestra; sem senha mestra, só
neste usuário do Windows. README: como voltar uma cópia (fechar o Doorman e trocar o `doorman.db`).

**Testes**: ida e volta com deriva por reflexão, senha errada, arquivo adulterado, restaurar recifra as
senhas e mantém os hashes, retenção apaga só o padrão certo, backup com dados ainda no WAL.

Commit: `Backup completo, restauração e backup automático`.

## 3.3 — JSON e Copiar senha

**Exportar JSON** (Conexões → Exportar → **JSON**): `format: "doorman-json"`, `version: 1`, indentado.
Conexões escolhidas (ou todas), com regras, permissões e instruções; opcionalmente clientes (sem token nem
hash) e configurações. Sem senhas por padrão: a chave `password` **não existe** no arquivo.

**Incluir senhas em texto aberto** (caixa desligada por padrão):

- Só pela interface. Nenhuma ferramenta MCP, flag ou argumento faz isso.
- Aviso vermelho: qualquer programa no seu usuário do Windows, inclusive uma IA, consegue ler o arquivo.
- Pede a **senha mestra de novo** (`VerifyMasterPassword`). Sem senha mestra: confirmação digitada, e a tela
  diz que essa trava é fraca.
- Registra `PlaintextExported` (quantas conexões e o nome do arquivo).
- Não prometer que permissões de arquivo protegem contra programas do mesmo usuário.

**Importar JSON** (Conexões → Importar → **JSON**): cria as conexões desativadas; senhas presentes são
cifradas na hora. Clientes e configurações do arquivo são ignorados (clientes precisam de token novo).

**Copiar senha** (menu "…" da conexão; não aparece com wallet ou autenticação do Windows): pede a senha mestra
(sem ela, confirmação simples); copia com `IsAllowedInHistory = false` e `IsRoamable = false`; depois de
30 s, limpa a área de transferência **só se ainda tiver o mesmo conteúdo**; registra `PasswordCopied`.

**Testes**: deriva por reflexão no JSON; sem senhas → nenhuma chave `password`; importar com e sem senha;
senha mestra errada bloqueia; área de transferência por uma abstração testável.

Commit: `Exportação em JSON e cópia de senha`.

## 3.4 — Configurar a IA com um clique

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

## 3.5 — `find_columns` e `get_source`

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

## 3.6 — Bandeja e telas

- **Bandeja**: menu **Conexões ▸** com cada conexão → Ativar 1 h / 4 h / até o fim do dia / Desativar;
  **Pausar tudo** / **Retomar**; **Abrir**; **Sair**. Cofre bloqueado: itens desligados e **Desbloquear**.
- **Conexões**: busca (nome, descrição, endereço), filtros de ambiente e tipo, **Testar todas** (no máximo 4
  ao mesmo tempo, resultado no cartão).
- **Painel**: "Mais lentas hoje" e "Bloqueios por cliente".
- **Em uso**: pedido em `AwaitingApproval` aparece só como aprovação pendente.

**Testes**: filtros e busca no VM; consultas de estatística no Storage; estado no monitor de atividade.

Commit: `Bandeja com conexões, busca e melhorias das telas`.

## 3.7 — Lançamento 0.3.0

Revisão final (build sem avisos, também com `-p:LangVersion=14`; todos os testes; prints de todas as telas;
`dotnet list package --vulnerable --include-transitive` vazio), `Version` 0.3.0, `development` → `main`
(`--no-ff`), tag `v0.3.0`. O dono envia a tag (ou o fluxo decidido para a release automática).

**O dono testa**: importar do tnsnames real, configurar o Claude Code real, backup e restauração do cofre
real, exportação com senhas, bandeja.

---

# Versão 0.4 — Controle fino

| Fase | O quê | Branch | Toca em | Depende de |
|---|---|---|---|---|
| 4.0 | Contratos v4 e migração 4 | `feature/contratos-v4` | Core, Storage, formatos | 0.3.0 |
| 4.1 | Consultas salvas | `feature/consultas-salvas` | Storage, Gateway, Mcp, App (tela nova) | 4.0 |
| 4.2 | Máscara pelo conteúdo | `feature/mascara-conteudo` | Gateway (máscara), App (Permissões) | 4.0 |
| 4.3 | Dois usuários por conexão | `feature/usuario-escrita` | Providers, Gateway, editor, formatos | 4.1, 4.2 |
| 4.4 | Aprovar parecidas por um tempo | `feature/aprovar-parecidas` | Gateway (aprovação), App (aprovação, Em uso) | 4.3 |
| 4.5 | Prévia com amostra do antes e depois | `feature/previa-amostra` | Providers, Gateway, App (aprovação) | 4.4 |
| 4.6 | Trava de custo | `feature/trava-custo` | Providers (estimativa), Gateway, App (Permissões) | 4.5 |
| 4.7 | Lançamento 0.4.0 | `main` | — | todas |

**Ordem**: 4.0 → 4.1 e 4.2 em paralelo → 4.3 → 4.4 → 4.5 → 4.6 → 4.7 (o resto mexe no mesmo caminho do gateway).

**Áreas da fase 4.0** (fechadas sobre o código da 0.3): consulta salva (registro, repositório, tabela);
`ConnectionRules` com tipos de máscara por conteúdo e limite de linhas estimadas; usuário de escrita na
conexão; concessão de aprovação no broker; amostra na `ApprovalRequest`; estimativa no provider. Os três
formatos ganham os campos novos (o teste de deriva cobra).

## 4.1 — Consultas salvas

- Tela **Consultas salvas**: nome (identificador), descrição, conexão, SQL com parâmetros nomeados, tipo e
  padrão de cada parâmetro, **Dispensar aprovação**.
- MCP: `list_saved_queries(connection?)` e `run_saved_query(name, parameters)`. **Nenhuma** ferramenta cria
  ou edita consulta salva.
- Parâmetros sempre **vinculados**, nunca concatenados. A consulta é analisada de novo a cada execução.
- Permissões da conexão e cliente somente leitura continuam valendo. Mudou o SQL → a dispensa de aprovação
  volta a desligada.
- Commit: `Consultas salvas para a IA`.

## 4.2 — Máscara pelo conteúdo

- Permissões → **Mascarar pelo conteúdo**: CPF, CNPJ, e-mail, telefone. Padrão ligado em conexões novas de
  Produção.
- CPF e CNPJ conferidos pelos dígitos verificadores (menos falso positivo); valores numéricos completados com
  zeros à esquerda antes de conferir (CPF guardado como número perde os zeros).
- Vale em todo resultado que vai para a IA: `run_query`, consultas salvas e a amostra da prévia (4.5).
- Commit: `Máscara de dados sensíveis pelo conteúdo`.

## 4.3 — Dois usuários por conexão

- Editor: **Usuário para gravar** (opcional, usuário e senha). Leituras sempre pelo usuário principal;
  gravações pelo de escrita, só quando permitidas e aprovadas; a prévia (3e da 0.2) usa o de escrita.
- **Verificar privilégios** confere os dois e avisa se o de leitura consegue gravar.
- `.doorman`, backup e JSON levam os campos novos.
- Commit: `Usuário separado para gravações`.

## 4.4 — Aprovar parecidas por um tempo

- Aprovação (janela, notificação e Em uso): **Aprovar e liberar parecidas por 10 min** (duração configurável).
- "Parecida" = mesmo cliente, mesma conexão, mesmos tipos de operação e mesmos objetos
  (`ReferencedObjects`, que é aproximado). Uma liberação de UPDATE nunca cobre DELETE.
- Limite de linhas alteradas continua valendo. Liberações aparecem no Em uso com **Revogar** e acabam ao
  bloquear, pausar ou fechar o Doorman. O histórico marca o que passou por liberação.
- Commit: `Liberação temporária de pedidos parecidos`.

## 4.5 — Prévia com amostra

- Com a prévia ligada, a aprovação mostra até 5 linhas antes e depois, com a máscara aplicada.
- SQL Server: `OUTPUT deleted.*, inserted.*`; em tabela com trigger ativa o `OUTPUT` sem `INTO` falha →
  volta para só a contagem.
- Oracle: só UPDATE/DELETE de uma tabela; lê os `ROWID` das linhas-alvo antes e relê depois.
- INSERT e MERGE: só a contagem.
- Commit: `Amostra das linhas na prévia da aprovação`.

## 4.6 — Trava de custo

- Permissões → **Pedir aprovação acima de N linhas estimadas** (desligado por padrão). Vale para leituras
  (`run_query` e consultas salvas).
- Usar **linhas estimadas**, não custo (as unidades de custo mudam entre bancos). Oracle: cardinalidade da
  linha 0 do plano (mesma mecânica do `explain_query`, com rollback); SQL Server: `SHOWPLAN_XML`.
- Se a estimativa falhar (sem permissão, por exemplo): **Rodar mesmo assim** (padrão) ou **Pedir aprovação**.
  O histórico guarda a estimativa.
- Commit: `Aprovação para consultas com muitas linhas estimadas`.

## 4.7 — Lançamento 0.4.0

Como a 3.7. **O dono testa**: consultas salvas no Oracle, máscara em dados reais, usuário de escrita,
amostra no Oracle, estimativa no Oracle.

---

# Versão 0.5 — Projeto aberto

| Fase | O quê | Branch | Toca em | Depende de |
|---|---|---|---|---|
| 5.0 | Contratos v5 | `feature/contratos-v5` | Core, SqlAnalysis (dialetos) | 0.4.0 |
| 5.1 | Interface em inglês | `feature/ingles` | App (resw, Configurações), AGENTS.md, README | 5.0 |
| 5.2 | PostgreSQL | `feature/postgresql` | SqlAnalysis, Providers, editor, formatos | 5.1 |
| 5.3 | MySQL | `feature/mysql` | SqlAnalysis, Providers, editor, formatos | 5.2 |
| 5.4 | winget | `feature/winget` | `installer/winget/`, release.yml | 5.0 |
| 5.5 | Assinatura do MSI | `feature/assinatura` | release.yml, build-installer.ps1, Updates | 5.0 |
| 5.6 | Lançamento 0.5.0 | `main` | — | todas |

**Ordem**: 5.0 → 5.1 → 5.2 → 5.3 (a 5.1 vem antes para que os textos novos já nasçam nas duas línguas).
A 5.4 e a 5.5 correm em paralelo com qualquer uma (só `.github/` e `installer/`).

**Áreas da fase 5.0**: `DatabaseKind.PostgreSql` e `MySql`; dialeto na análise de SQL; idioma em `AppSettings`.

## 5.1 — Interface em inglês

- **Antes de traduzir**: provar como trocar o idioma num app WinUI sem pacote (sobreposição do idioma do
  MRT Core). Se não der, segue o idioma do Windows, sem opção na tela.
- `Strings/en-US/*.resw` para todos os arquivos; teste de paridade de chaves entre pt-BR e en-US.
- Configurações → **Idioma** (Automático / Português / English), com reinício.
- `AGENTS.md`: a regra de idioma passa a exigir o texto nos dois `.resw`. README em inglês conforme a decisão
  pendente. Prints das telas nos dois idiomas.
- Commit: `Interface em inglês`.

## 5.2 — PostgreSQL

- Npgsql. Análise de SQL (o núcleo de segurança): strings com `$$`/`$tag$` e `E''`, `::`, identificadores
  com aspas; `DO` e funções = código; `COPY` e `SET ROLE`/`SET SESSION AUTHORIZATION` bloqueados;
  `FOR UPDATE/SHARE` = trava; `SELECT INTO` cria tabela; `dblink`/FDW = outro banco.
- Leitura: `SET TRANSACTION READ ONLY`. Plano: `EXPLAIN (FORMAT TEXT)`. Metadados por `information_schema` e
  `pg_catalog`; código por `pg_get_viewdef`/`pg_get_functiondef`.
- Editor: host, porta, banco, modo SSL. Testes de integração pulados sem servidor; na CI, verificar se a
  imagem Windows tem PostgreSQL instalado e subir o serviço, senão pular.
- `AGENTS.md`: atualizar a linha do projeto (bancos suportados).
- Commit: `Suporte a PostgreSQL`.

## 5.3 — MySQL

- MySqlConnector. Análise de SQL: crases, comentário `#`, e **`/*! ... */` é código executável** (analisar o
  conteúdo ou bloquear); `DELIMITER` rejeitado; `LOAD DATA`, `SELECT ... INTO OUTFILE/DUMPFILE` e `HANDLER`
  bloqueados; `LOCK TABLES` e `FOR UPDATE`/`LOCK IN SHARE MODE` = trava.
- Leitura: `START TRANSACTION READ ONLY`. Plano: `EXPLAIN FORMAT=TREE` (com `EXPLAIN` simples de reserva).
  Metadados por `information_schema`; código por `SHOW CREATE`. Anotar diferenças do MariaDB.
- Testes como na 5.2.
- Commit: `Suporte a MySQL`.

## 5.4 — winget

- Manifestos em `installer/winget/` (por usuário, tipo `wix`, localidades pt-BR e en-US).
- Passo no `release.yml` que atualiza o manifesto e abre a PR com `wingetcreate`, **pulado sem o segredo** do
  token. A primeira PR e o token são do dono.
- Commit: `Manifesto do winget`.

## 5.5 — Assinatura do MSI

- `release.yml` assina `Doorman.exe`, `Doorman.Bridge.exe` e o MSI quando os segredos existirem; sem eles, o
  passo é pulado e a release sai como hoje.
- Atualizador: continua conferindo o SHA-256; conferir a assinatura só quando a versão em execução já for
  assinada (não travar a passagem de não assinada para assinada).
- Commit: `Assinatura do instalador`.

## 5.6 — Lançamento 0.5.0

Como a 3.7. **O dono testa**: idioma, PostgreSQL e MySQL reais, instalação pelo winget, MSI assinado.

---

## Revisão de cada fase (checklist do revisor)

- `dotnet build` do App sem erros **e sem avisos** (também com `-p:LangVersion=14`); todos os projetos de
  teste passando; nenhum pacote vulnerável.
- Regras do `AGENTS.md`: textos no `.resw`, curtos; nada de nomes internos; diálogos por `ShowThemedAsync`.
- Telas: print nos temas claro e escuro, alinhamento e textos sem corte; prints só com dados fictícios.
- Segurança: nenhum log de SQL, senha, token ou resultado; nenhum caminho novo que pule o gateway; o agente
  não tocou em tnsnames nem em configuração de IA reais.
- Formatos: teste de deriva passando.
- Commit com a mensagem da fase, sem corpo e sem coautor; merge `--no-ff` em `development`.
