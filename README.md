# Doorman

Doorman guarda as senhas dos seus bancos **Oracle**, **SQL Server**, **PostgreSQL** e **MySQL** e deixa **qualquer IA compatível com
MCP** (Claude Code, Claude Desktop, Cursor, VS Code/Copilot, Codex CLI, Gemini CLI...) consultá-los
**sem nunca receber a senha**. A IA só enxerga ferramentas; quem abre a conexão é o Doorman, que aplica as
suas regras, pede a sua aprovação quando você quiser e registra tudo.

A especificação completa está em [docs/PLAN.md](docs/PLAN.md).

## Como funciona

```
IA ──MCP (HTTP, token do cliente)──► Doorman (127.0.0.1:7410/mcp) ──usuário e senha──► Oracle / SQL Server / PostgreSQL / MySQL
```

- **Leitura sempre liberada**; escrita (INSERT, UPDATE, DELETE, MERGE, DDL, código, várias instruções,
  travas, outros bancos) **desligada por padrão**, liberada por conexão na tela **Permissões**, cada uma
  com a opção **Pedir aprovação**.
- Leituras rodam em transação somente leitura; escritas em uma transação, com limite de linhas alteradas.
- Cada pedido vai para o **Histórico** (o SQL fica cifrado; o resultado nunca é gravado).
- Colunas sensíveis (CPF, nome...) são mascaradas no resultado; linhas são limitadas por conexão.
- O Doorman só escuta em `127.0.0.1`. Cada IA tem o seu **token** (tela **Clientes de IA**); um cliente
  pode ser **somente leitura**, mesmo onde a conexão permite gravar.
- Conexões Oracle podem usar a **wallet do Oracle**: o Doorman não guarda senha nenhuma.
- O **Console** é a sua área de SQL: editor com autocomplete, grade com edição de dados e transações manuais
  (Commit e Rollback). As IAs não têm acesso a ele.

## Instalar

Baixe `Doorman-<versão>.msi` em **Releases** e execute. A instalação é por usuário (não pede
administrador), em `%LOCALAPPDATA%\Programs\Doorman`, com atalhos no Menu Iniciar e na área de trabalho.

- **Aviso do Windows**: o MSI não é assinado, então o SmartScreen pode alertar no primeiro download
  (**Mais informações → Executar assim mesmo**). Confira antes o SHA-256 com o `.sha256` da mesma release:
  `Get-FileHash Doorman-<versão>.msi`.
- **Dados**: `doorman.db` e `logs` ficam ao lado do `Doorman.exe` e não fazem parte do instalador.
  Atualizar não mexe neles e desinstalar os mantém; para apagar tudo, remova a pasta depois.
- **Atualização**: a cópia instalada procura versões novas nas releases e se atualiza com um clique
  (desligável em **Configurações → Atualizações**).

Na primeira vez, o assistente pede:

1. **Senha mestra** (recomendado) ou **sem senha mestra**. Sem ela, o Doorman abre sozinho, mas qualquer
   programa rodando com o seu usuário do Windows — inclusive o terminal de uma IA — consegue decifrar as
   senhas salvas.
2. A porta do servidor MCP (padrão 7410).

### Vindo de uma cópia solta

Feche a cópia antiga (bandeja → **Sair**), instale o MSI sem abrir o Doorman e copie os arquivos
`doorman.db*` da pasta antiga para `%LOCALAPPDATA%\Programs\Doorman`. Porta e tokens continuam os
mesmos, então a configuração das IAs não muda. Depois, apague a pasta antiga.

## winget

Cada release gera os manifestos do winget (identificador `mrcsmcl.Doorman`) e os anexa à execução do
workflow como o artefato `winget-manifests-<versão>`. O workflow não usa token e não envia nada.

- **Primeira versão** (uma vez, pelo dono): baixe o artefato e envie com
  `wingetcreate submit --token <PAT> <pasta dos manifestos>`, ou abra uma PR manual em
  `microsoft/winget-pkgs` com os quatro arquivos em `manifests\m\mrcsmcl\Doorman\<versão>\`. Antes, confira com
  `winget validate --manifest <pasta>`.
- **Versões seguintes**: baixe o artefato da release e envie do mesmo jeito (ou
  `wingetcreate update mrcsmcl.Doorman --version <versão> --urls <url do MSI> --submit`).
- **Local**: `powershell -File tools\new-winget-manifests.ps1 -Version 0.2.1 -Sha256File Doorman-0.2.1.msi.sha256 -OutputDirectory C:\Temp\winget`
  gera os manifestos; `powershell -File tools\test-winget-manifests.ps1` confere o formato.
- O identificador e a licença ficam em um só lugar, nos parâmetros de `tools\new-winget-manifests.ps1`.

## Configurar uma IA

1. **Conexões → Nova conexão**: cadastre o banco, teste e use **Verificar privilégios** (o ideal é um
   usuário do banco só de leitura). Em **Instruções para a IA**, escreva o que ela deve saber desse banco.
2. **Ative** a conexão (pode ser por tempo: 1 h, 4 h, até o fim do dia).
3. **Clientes de IA → Novo cliente**: escolha o tipo. O Doorman mostra o token **uma única vez** e a
   configuração pronta para colar. Exemplo para o Claude Code:

   ```powershell
   claude mcp add --transport http doorman http://127.0.0.1:7410/mcp --header "Authorization: Bearer dmn_..."
   ```

   Para IAs que só aceitam programas locais (stdio), como o Claude Desktop, a configuração usa o
   `Doorman.Bridge.exe` da mesma pasta, com o token na variável `DOORMAN_TOKEN`.

A IA passa a ter as ferramentas `list_connections`, `list_tables`, `describe_table`, `find_columns` (busca
colunas pelo nome), `get_source` (código de views, procedures, functions, packages e triggers), `run_query`,
`explain_query` (plano de execução, sem rodar a consulta), `execute_sql`, `list_saved_queries` e
`run_saved_query` (consultas que você prepara na tela **Consultas salvas**; a IA só informa os parâmetros).

## Backup e compartilhamento

- **Backup completo**: **Configurações → Backup → Fazer backup completo** gera um arquivo `.doorman` protegido
  por uma senha do arquivo (PBKDF2-SHA256 600.000 + AES-256-GCM, tudo cifrado). Leva as conexões com senhas, os
  clientes de IA (as IAs continuam com os mesmos tokens), as consultas salvas e as configurações; não leva o
  histórico. Para voltar: **Substituir tudo por um backup** em Configurações (pede para digitar a confirmação e
  apaga o que existe; as conexões voltam desativadas) ou **Restaurar de um backup** na primeira execução.
- **Backup automático**: em **Configurações → Backup**, uma cópia por dia do banco em `doorman-AAAAMMDD-HHmm.db`
  na pasta escolhida, guardando as últimas N (só arquivos com esse nome são apagados). A cópia abre com a sua
  senha mestra; sem senha mestra, só no mesmo usuário do Windows. Para voltar uma cópia: feche o Doorman
  (ícone da bandeja → Sair) e troque o `doorman.db` da pasta de dados (Configurações → Sobre) pela cópia,
  renomeada para `doorman.db`.
- **Compartilhar conexões**: **Conexões → Exportar → Arquivo .doorman** gera um arquivo com as conexões escolhidas
  (regras e permissões incluídas). As senhas só vão se você marcar **Incluir senhas**, protegidas por uma
  senha do arquivo que você passa ao colega por outro canal. **Importar** traz as conexões desativadas.
- **JSON**: **Conexões → Exportar → JSON** gera um JSON legível por outras ferramentas, com regras, permissões,
  instruções e consultas salvas; clientes de IA (sem token) e configurações são opcionais. Sem senhas por padrão.
  **Incluir senhas em texto aberto** pede a senha mestra de novo: qualquer programa no seu usuário do Windows,
  inclusive uma IA, consegue ler o arquivo. **Importar → JSON** traz as conexões desativadas, com as consultas salvas.
- **Copiar senha** (menu "…" da conexão): pede a senha mestra de novo, copia fora do histórico da área de
  transferência e limpa depois de 30 s se ela ainda tiver a senha.

## Limites que você deve conhecer

- A análise do SQL é cuidadosa, mas é a **permissão do usuário no banco** que impede gravações de verdade.
- A máscara olha o nome da coluna no resultado: `SELECT CPF AS X` passa. Em produção, prefira views
  mascaradas.
- **Executar código** (blocos PL/SQL/T-SQL, EXEC) e **DDL** não podem ser desfeitos como as outras
  escritas.
- Uma aprovação demorada pode estourar o tempo limite de ferramenta da IA.
- Com **Mostrar prévia antes de aprovar**, as linhas alteradas ficam travadas no banco até você responder.
- Com a wallet do Oracle, qualquer programa no seu usuário do Windows também consegue usá-la.

## Desenvolvimento

| Projeto | O que faz |
|---|---|
| `src/Doorman.Core` | Contratos (modelos e interfaces) |
| `src/Doorman.Security` | Cofre (AES-256-GCM, PBKDF2, DPAPI), tokens, arquivo `.doorman` |
| `src/Doorman.SqlAnalysis` | Separa e classifica o SQL |
| `src/Doorman.Storage` | SQLite (`doorman.db`) |
| `src/Doorman.Providers` | Oracle (ODP.NET), SQL Server (SqlClient), PostgreSQL (Npgsql) e MySQL (MySqlConnector) |
| `src/Doorman.Gateway` | Regras, permissões, aprovação, máscara, histórico |
| `src/Doorman.Assistant` | Assistente de IA do dono (Anthropic ou compatível com OpenAI); ainda sem tela |
| `src/Doorman.Mcp` | Servidor MCP HTTP, autenticação por token |
| `src/Doorman.App` | Interface WinUI 3 (textos em `Strings/pt-BR/*.resw`) |
| `src/Doorman.Bridge` | Ponte stdio ↔ HTTP |
| `src/Doorman.Updates` | Atualização pelas releases do GitHub |
| `installer` | Instalador MSI (WiX 5) |

Regras para quem programa (pessoas e IAs) em [AGENTS.md](AGENTS.md); fases em andamento em
[docs/ROADMAP.md](docs/ROADMAP.md). A CI (`.github/workflows/ci.yml`) compila e testa cada push e PR.

Branches e lançamento:

- `development` recebe o trabalho; `main` **só recebe o merge da `development`** (merge commit, sem squash
  nem rebase) e nunca um commit direto.
- Para lançar: suba `<Version>` no `Directory.Build.props` na `development` e faça o merge para `main` (PR).
  O `release.yml` confere que o commit é esse merge e que a versão é nova (`tools/check-release.ps1`), roda os
  testes, gera o MSI, cria a tag `vX.Y.Z` e a release. Ninguém cria tag à mão.
- Em cada clone, ligue uma vez o hook que recusa commit na `main`:

```powershell
git config core.hooksPath .githooks
```

```powershell
dotnet build src\Doorman.App\Doorman.App.csproj
```

```powershell
Get-ChildItem tests\*\*.csproj | ForEach-Object { dotnet test $_.FullName }
```

Argumentos úteis para desenvolver (nunca com a pasta de dados real):

- `--data-dir C:\Temp\doorman-dev` usa outra pasta de dados (ou a variável `DOORMAN_DATA_DIR`).
- `--dev-seed` cria um cofre sem senha com conexões, clientes e histórico de exemplo numa pasta vazia.
- `--open Connections` abre direto numa tela (`Dashboard`, `Connections`, `Permissions`, `Clients`,
  `Activity`, `History`, `Settings`).
- `--minimized` inicia só na bandeja.
- `--port 7499` usa outra porta do MCP só nessa execução. Cada pasta de dados é uma instância separada, então
  dá para testar ao lado do Doorman em uso.

```powershell
powershell -File tools\build-installer.ps1 -Version 0.2.0 -Output C:\Temp\doorman-msi
```

`tools\publish.ps1` gera a pasta do programa; `tools\build-installer.ps1` gera o MSI e o `.sha256`;
`tools\capture-window.ps1` abre o app e salva um print da janela; `tools\make-icons.ps1` gera os ícones.

Código, identificadores e comentários em inglês; textos da interface em pt-BR, sempre nos `.resw`.
