# AGENTS.md — Doorman

Regras para quem programa neste repositório (pessoas e modelos). Leia também `docs/PLAN.md` (especificação)
e `docs/ROADMAP.md` (fases em andamento).

## Projeto

App de Windows (WinUI 3, Windows App SDK, .NET 10, C#, sem pacote MSIX) que guarda credenciais de bancos
Oracle, SQL Server, PostgreSQL e MySQL e deixa IAs consultarem pelo MCP sem ver as credenciais. Projetos em `src/`, testes em
`tests/` (xUnit), ferramentas em `tools/`.

## Comandos

```powershell
dotnet build src/Doorman.App/Doorman.App.csproj -v q -nologo
Get-ChildItem tests\*\*.csproj | ForEach-Object { dotnet test $_.FullName -v q -nologo }
git config core.hooksPath .githooks   # uma vez por clone: recusa commit na main
powershell -File tools\capture-window.ps1 -ExePath "src\Doorman.App\bin\Debug\net10.0-windows10.0.19041.0\win-x64\Doorman.exe" -OutFile <png> -WaitSeconds 20 -Arguments @('--data-dir','C:\Temp\doorman-<algo>','--dev-seed','--port','7499','--open','<Tela>')
```

Telas para `--open`: `Dashboard`, `Connections`, `Permissions`, `Clients`, `Activity`, `SavedQueries`, `Console`, `History`, `Settings`.

## Regras que não se discutem

- **Idioma**: código, identificadores e comentários em inglês. **Todo texto de tela em pt-BR, só nos
  `.resw`** (`Strings/pt-BR/<Tela>.resw`): XAML com `x:Uid="/<Tela>/<Chave>"`, C# com `Loc.Get/Format/Enum`.
  Nunca texto em português literal no XAML ou no C#.
- **Textos curtos**: diga o que é e pronto. Nada de descrição que repete o título.
- **Genérico**: nenhum nome de empresa, cliente, produto interno, host, IP ou usuário real — em código,
  testes, dados de exemplo e docs. Use nomes como `VENDAS_DEV`, `ESTOQUE_HML`, `CLIENTES`, `db.local`.
- **Diálogos**: sempre por `dialog.ShowThemedAsync()` (estilo do Windows 11 e tema do app). Nada de
  `SettingsCard` dentro de diálogo: use formulário com `Header` nos campos.
- **Visual**: estilos e espaçamentos de `Themes/Styles.xaml`; gráficos com a cor de destaque do Windows
  (`DoormanChart*Brush`); funcionar no tema claro e no escuro.
- **Segurança**: nunca registrar em log SQL, senha, token ou resultado. Toda chamada de IA passa pelo
  `QueryGateway`. O usuário do banco é a barreira real; o Doorman é a segunda.
- **Contratos**: `src/Doorman.Core` e as migrações do SQLite só mudam pelo revisor (ver `docs/ROADMAP.md`).
- **Branches**: nunca commite na `main`; ela só recebe o merge da `development`, e esse merge lança a versão.
  Nunca crie tag à mão nem use `--no-verify`.

## Processos e o Doorman real

O Doorman instalado do dono pode estar aberto, atendendo o MCP do Claude. **Nunca** use
`Stop-Process -Name Doorman`. Pare só as suas instâncias, pelo caminho:

```powershell
Get-Process Doorman -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$PWD*" } | Stop-Process -Force
```

Em testes manuais, sempre `--data-dir` próprio (nunca a pasta de dados real) e `--port` diferente de 7410.

Nunca leia nem grave o tnsnames real nem as configurações reais das IAs (lista em `docs/ROADMAP.md`). A partir
da 0.3, use `--tns-root` e `--client-config-root` com pastas de teste.

## Pronto quer dizer

- Build sem erros **e sem avisos**; todos os testes passando (inclusive os que você não tocou).
- Telas novas ou alteradas conferidas por print nos dois temas.
- `docs/PLAN.md` atualizado quando o comportamento muda.
- Quem implementa **não commita**: deixa as mudanças no worktree e lista os arquivos alterados. O revisor
  commita com a mensagem da fase em pt-BR, **uma linha, sem corpo, sem `Co-Authored-By`**. Nunca faça push.
