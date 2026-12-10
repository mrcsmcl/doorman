# Doorman — Roteiro da versão 0.2

> Documento de execução. Quem implementar (pessoa ou modelo) lê antes o [AGENTS.md](../AGENTS.md) e o
> [PLAN.md](PLAN.md). Cada fase diz o que fazer, em que branch, como verificar e com que mensagem commitar.

## Decisões

| Tema | Decisão |
|---|---|
| Repositório | **Público** no GitHub. Nada interno no código ou nos docs (hosts, IPs, usuários, nomes de clientes). |
| Branches | `main` = só versões lançadas (tag `vX.Y.Z`). `development` = integração. Trabalho em `feature/<nome>` a partir de `development`. |
| Merge | `feature/*` → `development` com `--no-ff` depois da revisão. Lançamento: `development` → `main` com `--no-ff` + tag. |
| Commits | Quem implementa **não commita**: deixa as mudanças no worktree e lista os arquivos. O revisor confere e commita localmente. Mensagem em pt-BR, **uma linha, sem corpo, sem coautor**. Push só pelo dono, pelo GitHub Desktop. |
| Instalador | MSI por usuário (WiX), em `%LOCALAPPDATA%\Programs\Doorman`. Os dados continuam ao lado do exe. |
| Atualização | Automática pelas Releases do GitHub (repositório público, sem token). |

## Fases

| Fase | O quê | Quem | Branch | Depende de |
|---|---|---|---|---|
| 0 | Histórico de commits, `main`/`development`, tag `v0.1.0` | revisor (Opus) | `main` | — |
| 1 | Contratos v2, migração 2, isolamento de desenvolvimento | revisor (Opus) | `feature/contratos-v2` | 0 |
| 2 | CI de build e testes (+ dependabot) | agente Sonnet | `feature/ci` | 1 |
| 3a | Instruções por conexão para a IA | agente Sonnet | `feature/instrucoes-conexao` | 1 |
| 3b | Cliente somente leitura | agente Sonnet | `feature/cliente-somente-leitura` | 3a |
| 3c | Wallet do Oracle (sem senha no Doorman) | agente Sonnet | `feature/wallet-oracle` | 3b |
| 3d | `explain_query` (plano de execução) | agente Sonnet | `feature/explain-query` | 3c |
| 3e | Prévia das alterações na aprovação | agente Sonnet | `feature/previa-aprovacao` | 3d |
| 4 | Instalador MSI e workflow de release | agente Sonnet | `feature/instalador` | 2 |
| 5 | Atualização automática pelo GitHub | agente Sonnet | `feature/auto-atualizacao` | 4 |
| 6 | Lançamento `v0.2.0` e migração dos dados | revisor + dono | `main` | todas |

As fases 3x são **sequenciais** (mexem nos mesmos arquivos: gateway, MCP, telas). A fase 2 pode correr em
paralelo com a 3a (só `.github/`). Cada agente trabalha num worktree próprio, com `--data-dir` e `--port`
próprios (7498, 7499...); o revisor confere, roda tudo, commita e faz o merge.

---

## Estado em 10/12/2026

Fases 0 a 6 concluídas: `development` integrada em `main`, com a tag `v0.2.0` (só local). Build sem avisos
(inclusive com C# 14, o compilador da CI) e 670 testes (15 de integração no SQL Server LocalDB). As
dependências afetadas pelo alerta GHSA-jhxf-6qff-p2jg foram atualizadas.

Falta o dono: push de `main`, `development` e da tag (dispara a release), instalar o MSI e migrar os dados
(passo 4 da fase 6).

Ainda sem verificação real:

- Oracle: wallet (3c), `explain_query` (3d) e prévia das alterações (3e). No SQL Server, as três partes
  equivalentes rodaram no LocalDB.
- Instalar o MSI de verdade (só foi gerado e inspecionado) e uma atualização automática completa (precisa
  de uma release publicada).
- CI e release: só rodam depois do primeiro push.

Um MSI gerado localmente leva o runtime da SDK instalada: use uma SDK atualizada (o runtime 10.0.15 está no
alerta acima). A release do GitHub usa a SDK 10 mais recente.

Melhoria anotada: na tela Em uso, um pedido em prévia aparece em "Aprovações pendentes" e também em
"Consultas em execução" (o `RunningQuery` não tem estado de espera).

---

## Fase 0 — Histórico e branches

O código até aqui (v0.1.0) foi feito sem commits. Reconstruir em commits lógicos, cada um compilando, na
ordem das dependências. O conteúdo final é idêntico ao que estava preparado (conferido com `git write-tree`
antes e depois).

| # | Mensagem | Arquivos |
|---|---|---|
| 1 | `Estrutura da solução e contratos do Core` | `.editorconfig`, `.gitattributes`, `.gitignore`, `Directory.Build.props`, `docs/PLAN.md`, `src/Doorman.Core/` |
| 2 | `Cofre de credenciais, tokens e arquivo de conexões` | `src/Doorman.Security/`, `tests/Doorman.Security.Tests/` |
| 3 | `Análise e classificação de SQL` | `src/Doorman.SqlAnalysis/`, `tests/Doorman.SqlAnalysis.Tests/` |
| 4 | `Armazenamento local em SQLite` | `src/Doorman.Storage/`, `tests/Doorman.Storage.Tests/` |
| 5 | `Provedores Oracle e SQL Server` | `src/Doorman.Providers/`, `tests/Doorman.Providers.Tests/` |
| 6 | `Gateway de regras, permissões e aprovações` | `src/Doorman.Gateway/`, `tests/Doorman.Gateway.Tests/` |
| 7 | `Servidor MCP com autenticação por token` | `src/Doorman.Mcp/`, `tests/Doorman.Mcp.Tests/` |
| 8 | `Ponte stdio para clientes MCP locais` | `src/Doorman.Bridge/`, `tests/Doorman.Bridge.Tests/` |
| 9 | `Aplicativo WinUI 3` | `src/Doorman.App/`, `tools/make-icons.ps1` |
| 10 | `Publicação, ferramentas e README` | `tools/publish.ps1`, `tools/capture-window.ps1`, `README.md`, `Doorman.slnx` |

Depois: renomear `master` → `main`, tag `v0.1.0`, criar `development` a partir de `main` e commitar nela
`Roteiro da versão 0.2 e convenções para agentes` (este arquivo, `AGENTS.md`, `CLAUDE.md`).
Conferir que `.vs/`, `.artifacts/`, `bin/`, `obj/`, `publish/` e qualquer `*.db` estão fora.

---

## Fase 1 — Contratos v2 (feita pelo revisor, depois congelada)

Todas as mudanças de contrato das fases 3–5 entram de uma vez, com **uma única migração 2**. Os agentes
não alteram `Doorman.Core` nem as migrações; se precisarem, pedem ao revisor.

**Core**

- `ConnectionProfile.AiInstructions` (`string`, padrão `""`): texto livre que a IA recebe em `list_connections`.
- `ConnectionProfile.UseWallet` (`bool`): Oracle com wallet (`User Id=/`), sem senha guardada no Doorman.
- `ConnectionRules.PreviewWritesBeforeApproval` (`bool`, padrão `false`): prévia das alterações (fase 3e).
  Fica no JSON de regras, sem coluna nova.
- `ConnectionSummary.Instructions` (`string`).
- `AiClient.ReadOnly` e `ClientContext.ReadOnly` (`bool`): cliente que só lê, mesmo onde a conexão permite gravar.
- `BlockReason.ClientReadOnly` (nova, traduzida em `Enums.resw`).
- `ApprovalRequest.PreviewAffectedRows` (`int?`): `null` = aprovação antes de executar; número = as
  instruções já rodaram numa transação aberta e esperam a decisão.
- `AppSettings.CheckForUpdates` (`bool`, padrão `true`).
- `IDatabaseProvider.ExplainAsync(profile, password, statement, timeoutSeconds, ct)` → `QueryResult` com uma
  coluna `PLAN` (uma linha do plano por registro). Não executa a consulta.
- `IDatabaseProvider.ExecuteWithConfirmationAsync(profile, password, request, confirm, ct)`: roda a escrita
  numa transação, chama `confirm(resultado, ct)` com a transação aberta, faz commit se `true` e rollback se
  `false`. Só DML.
- `IQueryGateway.ExplainQueryAsync(client, connection, sql, ct)` → `GatewayResult<QueryResult>`.
- As implementações existentes ganham esses membros lançando `NotSupportedException` até a fase que os
  implementa; os fakes dos testes são atualizados.

**Migração 2 (SQLite)**

```sql
ALTER TABLE connections ADD COLUMN ai_instructions TEXT NOT NULL DEFAULT '';
ALTER TABLE connections ADD COLUMN use_wallet INTEGER NOT NULL DEFAULT 0;
ALTER TABLE ai_clients ADD COLUMN read_only INTEGER NOT NULL DEFAULT 0;
```

Os repositórios leem e gravam os campos novos. Teste: banco criado na versão 1 sobe para 2 sem perder dados.

**Arquivo `.doorman`**: campos opcionais novos `aiInstructions` e `useWallet`; `version` continua `1`
(campos desconhecidos já são ignorados na leitura).

**Isolamento de desenvolvimento** (para agentes não brigarem com o Doorman real, que atende o MCP do Claude):

- A chave de instância única passa a incluir um hash da pasta de dados: outra pasta (`--data-dir`) = outra instância.
- `--port <n>` sobrepõe a porta do MCP só naquela execução (não grava nas configurações).
- `Directory.Build.props`: `AssemblyMetadata("DoormanRepository", $(DoormanRepository))` quando a
  propriedade vier do CI (`-p:DoormanRepository=dono/repo`); a versão vem de `-p:Version=`.

Commit: `Contratos v2, migração 2 e isolamento de desenvolvimento`.

---

## Fase 2 — CI (GitHub Actions)

- `.github/workflows/ci.yml`: em push para `main`/`development` e PR para elas; `windows-latest`;
  `actions/setup-dotnet` 10.x; cache do NuGet; `dotnet build` do App em Release (x64) e da Bridge;
  `dotnet test` de cada projeto de teste com `--logger trx`; publica os resultados como artefato;
  `concurrency` cancelando execuções antigas da mesma branch.
- `.github/dependabot.yml`: NuGet e GitHub Actions, semanal, alvo `development`.
- Investigar se a imagem `windows-latest` tem SQL Server LocalDB (`sqllocaldb info`). Se tiver, criar
  `tests/Doorman.Providers.IntegrationTests` (pulado quando não há LocalDB) cobrindo: leitura com rollback,
  limite de linhas alteradas, `ExecuteWithConfirmationAsync` com commit e rollback.
- Não dá para verificar o workflow sem push: validar a sintaxe localmente (actionlint, se disponível) e
  deixar claro no relatório.

Commit: `CI de build e testes no GitHub Actions`.

---

## Fase 3 — Funcionalidades

Cada uma: código + testes + telas conferidas por print nos dois temas + `docs/PLAN.md` atualizado.

### 3a — Instruções por conexão

- Editor de conexão, seção Identificação: campo multilinha **Instruções para a IA** (até 2.000 caracteres).
- `list_connections` devolve `instructions`; a descrição da ferramenta MCP menciona o campo.
- Exportar/importar `.doorman` carrega o campo.
- Commit: `Instruções por conexão para a IA`.

### 3b — Cliente somente leitura

- Diálogo do cliente: chave **Somente leitura**. O MCP preenche `ClientContext.ReadOnly`.
- Gateway: cliente somente leitura com SQL que não seja leitura pura → `Blocked/ClientReadOnly`
  (antes da checagem de permissões).
- `list_connections` devolve as **permissões efetivas** (conexão ∩ cliente): para esse cliente, só `SELECT`.
- Commit: `Cliente de IA somente leitura`.

### 3c — Wallet do Oracle

1. **Sonda antes de tudo**: com o ODP.NET gerenciado, `User Id=/` + `Data Source=<apelido>` + `Tns_Admin` da
   pasta da wallet, rodar `SELECT 1 FROM DUAL` num banco de desenvolvimento. Se não funcionar, parar e
   reportar (o formato da funcionalidade muda).
2. Editor (Oracle): chave **Usar a wallet do Oracle**; esconde usuário e senha; aviso curto: qualquer
   programa no seu usuário do Windows também consegue usar essa wallet.
3. Provider: com `UseWallet`, `User Id=/` e sem senha; `Tns_Admin` vindo do `TnsLocator`.
4. Gateway/telas: nenhuma senha é decifrada nem pedida para essas conexões.
- Commit: `Conexões Oracle pela wallet, sem senha no Doorman`.

### 3d — Plano de execução (`explain_query`)

- Ferramenta MCP `explain_query(connection, sql)` (read-only): mesmas regras do `run_query` (um único
  SELECT de leitura), sem aprovação (não executa a consulta), registrada no histórico.
- Oracle: `EXPLAIN PLAN` grava na `PLAN_TABLE` e por isso **falha em `SET TRANSACTION READ ONLY`**
  (ORA-01456): rodar numa transação normal com rollback; ler com
  `DBMS_XPLAN.DISPLAY('PLAN_TABLE', :id, 'TYPICAL')`.
- SQL Server: `SET SHOWPLAN_TEXT ON` em lote separado, a consulta, `SET SHOWPLAN_TEXT OFF`; sem a permissão
  SHOWPLAN, erro claro.
- Commit: `Plano de execução de consultas (explain_query)`.

### 3e — Prévia das alterações na aprovação

- Liga por conexão, na tela Permissões: **Mostrar prévia antes de aprovar** (padrão desligado), com o aviso
  de que as linhas ficam travadas enquanto você não responde.
- Vale só quando todas as instruções são INSERT/UPDATE/DELETE/MERGE e a aprovação é exigida. DDL, código e
  outros casos continuam com aprovação antes de executar.
- Gateway: `ExecuteWithConfirmationAsync`; o `confirm` abre a aprovação com `PreviewAffectedRows`. Aprovar →
  commit; negar ou expirar → rollback. O limite de linhas alteradas continua valendo antes da prévia.
- **Armadilha do timeout**: o gateway cancela a chamada em `TimeoutSeconds` + folga. Esse limite vale só para
  as instruções; a espera pela decisão é limitada pela expiração da aprovação e pelo cancelamento do cliente.
  Teste obrigatório: aprovação que chega depois de `TimeoutSeconds` ainda faz commit.
- Janela de aprovação e Em uso mostram "Vai alterar N linhas".
- Commit: `Prévia das alterações antes da aprovação`.

---

## Fase 4 — Instalador e release

- `installer/Doorman.Installer.wixproj` com **WixToolset.Sdk 5.x** (a v6+ exige aceitar a taxa de manutenção
  OSMF; não aceitar termos em nome do dono).
- `installer/Package.wxs`: por usuário (`Scope="perUser"`), `%LOCALAPPDATA%\Programs\Doorman`,
  `MajorUpgrade` (`Schedule="afterInstallInitialize"`), arquivos do publish, atalho no Menu Iniciar com
  **AUMID `Doorman.Desktop`** (o mesmo de `WindowIdentity`) e atalho na área de trabalho, ícone, idioma
  pt-BR. `doorman.db` e `logs\` não pertencem ao MSI e sobrevivem a atualizar e desinstalar.
- `tools/build-installer.ps1`: publica numa pasta limpa e gera `Doorman-<versão>.msi` e `Doorman-<versão>.msi.sha256` (formato do `sha256sum`: `<hex minúsculo>  Doorman-<versão>.msi`). A atualização automática (fase 5) depende exatamente desses nomes.
- `.github/workflows/release.yml`: em tag `v*.*.*`, versão da tag (`ProductVersion` com 3 números),
  `-p:DoormanRepository=${{ github.repository }}`, gera o MSI e cria a Release com MSI e `.sha256`;
  `workflow_dispatch` gera só o artefato.
- **Não gerar nem instalar o MSI na máquina do dono sem perguntar antes.**
- Commit: `Instalador MSI e publicação de releases`.

## Fase 5 — Atualização automática

- Projeto `src/Doorman.Updates` (+ testes): consulta `https://api.github.com/repos/<repo>/releases/latest`
  (sem token, `User-Agent` próprio), compara com a versão em execução, baixa o `.msi` por HTTPS e confere o
  SHA-256 com o `.sha256` da mesma release.
- Só ativo quando há `DoormanRepository` no assembly **e** o exe roda de `%LOCALAPPDATA%\Programs\Doorman`
  (instalação pelo MSI). Em build local ou cópia solta: desativado, com aviso nas Configurações.
- Configurações → Atualizações: versão atual, **Procurar atualizações automaticamente**, **Procurar agora**.
  Ao achar: InfoBar "Versão X disponível" com **Atualizar** → diálogo com as notas da release → baixa →
  `msiexec /i <msi> /passive /norestart` → o Doorman fecha e reabre depois da instalação.
- Sem assinatura de código: avisar no README que o Windows pode alertar no primeiro download manual.
- Commit: `Atualização automática pelas releases do GitHub`.

## Fase 6 — Lançamento 0.2.0

1. Revisão final em `development`: build sem avisos, todos os testes, prints de todas as telas.
2. `development` → `main` (`--no-ff`), tag `v0.2.0`. O dono faz o push de `main`, `development` e tags.
3. O workflow de release gera o MSI. O dono instala.
4. **Migrar os dados**: fechar o Doorman de `Desktop\Doorman App` (bandeja → Sair) e copiar o `doorman.db`
   para `%LOCALAPPDATA%\Programs\Doorman`. A configuração do MCP no Claude Code continua a mesma (porta e
   token iguais). Depois, apagar `Desktop\Doorman App`.

---

## Revisão de cada fase (checklist do revisor)

- `dotnet build` do App sem erros **e sem avisos**; todos os projetos de teste passando.
- Regras do `AGENTS.md`: textos no `.resw`, curtos; nada de nomes internos; diálogos por `ShowThemedAsync`.
- Telas: print nos temas claro e escuro, alinhamento e textos sem corte.
- Segurança: nenhum log de SQL, senha, token ou resultado; nenhum caminho novo que pule o gateway.
- Commit com a mensagem da fase, sem corpo e sem coautor; merge `--no-ff` em `development`.
