# Doorman

Doorman guarda as senhas dos seus bancos **Oracle** e **SQL Server** e deixa **qualquer IA compatível com
MCP** (Claude Code, Claude Desktop, Cursor, VS Code/Copilot, Codex CLI, Gemini CLI...) consultá-los
**sem nunca receber a senha**. A IA só enxerga ferramentas; quem abre a conexão é o Doorman, que aplica as
suas regras, pede a sua aprovação quando você quiser e registra tudo.

A especificação completa está em [docs/PLAN.md](docs/PLAN.md).

## Como funciona

```
IA ──MCP (HTTP, token do cliente)──► Doorman (127.0.0.1:7410/mcp) ──usuário e senha──► Oracle / SQL Server
```

- **Leitura sempre liberada**; escrita (INSERT, UPDATE, DELETE, MERGE, DDL, código, várias instruções,
  travas, outros bancos) **desligada por padrão**, liberada por conexão na tela **Permissões**, cada uma
  com a opção **Pedir aprovação**.
- Leituras rodam em transação somente leitura; escritas em uma transação, com limite de linhas alteradas.
- Cada pedido vai para o **Histórico** (o SQL fica cifrado; o resultado nunca é gravado).
- Colunas sensíveis (CPF, nome...) são mascaradas no resultado; linhas são limitadas por conexão.
- O Doorman só escuta em `127.0.0.1`. Cada IA tem o seu **token** (tela **Clientes de IA**).

## Instalar

Requisitos para compilar: Windows 10/11 x64 e .NET SDK 10. Quem só usa o programa publicado não precisa
instalar nada.

```powershell
powershell -File tools\publish.ps1 -Output C:\Ferramentas\Doorman
```

Abra `C:\Ferramentas\Doorman\Doorman.exe`. Use uma pasta onde você possa gravar: o `doorman.db` e a pasta
`logs` ficam ao lado do executável. Na primeira vez, o assistente pede:

1. **Senha mestra** (recomendado) ou **sem senha mestra**. Sem ela, o Doorman abre sozinho, mas qualquer
   programa rodando com o seu usuário do Windows — inclusive o terminal de uma IA — consegue decifrar as
   senhas salvas.
2. A porta do servidor MCP (padrão 7410).

## Configurar uma IA

1. **Conexões → Nova conexão**: cadastre o banco, teste e use **Verificar privilégios** (o ideal é um
   usuário do banco só de leitura).
2. **Ative** a conexão (pode ser por tempo: 1 h, 4 h, até o fim do dia).
3. **Clientes de IA → Novo cliente**: escolha o tipo. O Doorman mostra o token **uma única vez** e a
   configuração pronta para colar. Exemplo para o Claude Code:

   ```powershell
   claude mcp add --transport http doorman http://127.0.0.1:7410/mcp --header "Authorization: Bearer dmn_..."
   ```

   Para IAs que só aceitam programas locais (stdio), como o Claude Desktop, a configuração usa o
   `Doorman.Bridge.exe` da mesma pasta, com o token na variável `DOORMAN_TOKEN`.

A IA passa a ter as ferramentas `list_connections`, `list_tables`, `describe_table`, `run_query` e
`execute_sql`.

## Backup e compartilhamento

- **Backup**: feche o Doorman (ícone da bandeja → Sair) e copie o `doorman.db`. A cópia abre com a sua senha
  mestra em qualquer computador; sem senha mestra, só no mesmo usuário do Windows.
- **Compartilhar conexões**: **Conexões → Exportar** gera um arquivo `.doorman` com as conexões escolhidas
  (regras e permissões incluídas). As senhas só vão se você marcar **Incluir senhas**, protegidas por uma
  senha do arquivo que você passa ao colega por outro canal. **Importar** traz as conexões desativadas.

## Limites que você deve conhecer

- A análise do SQL é cuidadosa, mas é a **permissão do usuário no banco** que impede gravações de verdade.
- A máscara olha o nome da coluna no resultado: `SELECT CPF AS X` passa. Em produção, prefira views
  mascaradas.
- **Executar código** (blocos PL/SQL/T-SQL, EXEC) e **DDL** não podem ser desfeitos como as outras
  escritas.
- Uma aprovação demorada pode estourar o tempo limite de ferramenta da IA.

## Desenvolvimento

| Projeto | O que faz |
|---|---|
| `src/Doorman.Core` | Contratos (modelos e interfaces) |
| `src/Doorman.Security` | Cofre (AES-256-GCM, PBKDF2, DPAPI), tokens, arquivo `.doorman` |
| `src/Doorman.SqlAnalysis` | Separa e classifica o SQL |
| `src/Doorman.Storage` | SQLite (`doorman.db`) |
| `src/Doorman.Providers` | Oracle (ODP.NET) e SQL Server (SqlClient) |
| `src/Doorman.Gateway` | Regras, permissões, aprovação, máscara, histórico |
| `src/Doorman.Mcp` | Servidor MCP HTTP, autenticação por token |
| `src/Doorman.App` | Interface WinUI 3 (textos em `Strings/pt-BR/*.resw`) |
| `src/Doorman.Bridge` | Ponte stdio ↔ HTTP |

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

`tools\capture-window.ps1` abre o app e salva um print da janela; `tools\make-icons.ps1` gera os ícones.

Código, identificadores e comentários em inglês; textos da interface em pt-BR, sempre nos `.resw`.
