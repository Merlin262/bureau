# BUREAU

[![CI](https://github.com/Merlin262/bureau/actions/workflows/ci.yml/badge.svg)](https://github.com/Merlin262/bureau/actions/workflows/ci.yml)
[![Release](https://img.shields.io/github/v/release/Merlin262/bureau)](https://github.com/Merlin262/bureau/releases/latest)
[![Licença: MIT](https://img.shields.io/badge/licen%C3%A7a-MIT-blue.svg)](LICENSE)
![.NET 10](https://img.shields.io/badge/.NET-10%20Native%20AOT-512BD4)
![Svelte 5](https://img.shields.io/badge/Svelte-5-FF3E00)

**Painel de monitoramento e administração para servidores Linux domésticos.** O BUREAU reúne em uma única
interface — web, Android e iOS — as métricas do servidor, os serviços e contêineres que rodam nele, o DNS e os
aparelhos da rede, com alertas por push e ações remotas.

Foi projetado para hardware modesto (um notebook antigo, um mini PC, um Raspberry Pi): o backend é um binário
nativo de baixo consumo de memória e a interface recebe o estado em tempo real, sem esperar a rede a cada tela.

---

## Sumário

- [Recursos](#recursos)
- [Arquitetura](#arquitetura)
- [Instalação](#instalação)
- [Configuração](#configuração)
- [Observabilidade](#observabilidade)
- [Segurança](#segurança)
- [Desenvolvimento](#desenvolvimento)
- [Roteiro](#roteiro)
- [Licença](#licença)

## Recursos

| Área | O que oferece |
|---|---|
| **Painel** | CPU (total e por núcleo), memória e swap, tráfego, temperatura, tempo ligado e bateria do notebook usada como nobreak. Histórico persistido de até 90 dias. |
| **Serviços** | Serviços systemd escolhidos pela interface: estado, memória, tempo ativo, iniciar/parar/reiniciar e logs do journal ao vivo. |
| **Contêineres** | Docker via socket: estado, portas, iniciar/parar/reiniciar e logs. |
| **Pi-hole** | Estatísticas do Pi-hole v6, pausa temporária do bloqueio, consultas DNS ao vivo, bloquear ou liberar domínios e bloqueio de provedores de DNS seguro (DoH/DoT). |
| **Rede** | Monitor de sites e portas (latência e disponibilidade em 24 h, alerta de queda da internet); aparelhos com fabricante pelo MAC, apelidos e aviso de aparelho novo; o que cada aparelho acessa (ao vivo e nas últimas 24 h, por hora e por categoria); bloqueio de internet por aparelho e horário; Wake-on-LAN com endereços salvos e desligamento/reinício remoto de PCs Windows. |
| **Apps** | Integração com Home Assistant (resumo e acionamento de luzes e interruptores) e Jellyfin (biblioteca e sessões em andamento) e [SaveVault](https://github.com/Merlin262/savevault) (saves de jogos: espaço ocupado, economia e últimos backups). |
| **Sistema** | Discos, atualizações de pacotes (apt), jobs de backup, atualização automática do próprio BUREAU, terminal SSH no navegador, registro de acessos, backup e restauração da configuração, aparelhos conectados e energia (reinício, desligamento e desligamento automático por temperatura). |
| **Alertas** | Push quando um serviço ou contêiner cai, falta energia, o disco enche, a temperatura sobe, uma integração para de responder, um backup falha ou atrasa, há atualizações de segurança ou alguém acessa o painel de um IP desconhecido. A entrega é durável, com nova tentativa em caso de falha. |

**Aplicativo móvel.** A mesma interface empacotada com Capacitor: APK Android publicado a cada release, com push
nativo (Firebase) e desbloqueio por biometria; no iPhone, projeto iOS nativo (APNs) ou PWA com Web Push.
Detalhes em [docs/app-mobile.md](docs/app-mobile.md).

**Atalhos de teclado:** `1`–`7` alternam as seções, `Q`/`E` vão para a anterior/próxima e `Esc` fecha diálogos.

## Arquitetura

```
 ┌────────────── servidor Linux ──────────────┐
 │  BUREAU (binário nativo, usuário sem root)  │        navegador / app
 │                                             │       ┌──────────────┐
 │  coletores ─► barramento de eventos ─► SSE ─┼──────►│  Svelte 5    │
 │   /proc, /sys · systemd · Docker            │◄──────┤  (estado em  │
 │   Pi-hole · Home Assistant · Jellyfin · SV  │  REST │  tempo real) │
 │                                             │       └──────────────┘
 │  alertas ─► outbox ─► FCM · APNs · Web Push · ntfy
 └─────────────────────────────────────────────┘
```

| Camada | Tecnologia |
|---|---|
| Backend | C# / ASP.NET Core 10 (minimal APIs), **Native AOT**, JSON por source generator |
| Interface | Svelte 5 + Vite; Capacitor 8 para Android e iOS |
| Tempo real | Server-Sent Events: estado completo na conexão e só as mudanças depois |
| Persistência | Arquivos JSON e séries circulares binárias no `DataDir` (sem banco de dados) |
| Telemetria | OpenTelemetry (traces, métricas e logs via OTLP), opcional |

Decisões que mantêm o painel rápido em hardware antigo:

- **Binário nativo** — inicia em milissegundos e usa pouca memória; métricas lidas direto de `/proc` e `/sys`, sem processos externos.
- **Estado empurrado** — cada módulo publica no barramento; trocar de tela nunca espera uma requisição.
- **Coleta sob demanda** — com alguém conectado os coletores rodam em alta frequência; sem ninguém, só o necessário para os alertas.
- **Interface otimista** — ações refletem na tela imediatamente e o servidor confirma em seguida.
- **Assets pré-comprimidos** (Brotli/gzip) com cache imutável e service worker.

## Instalação

**Requisitos:** Debian 12+, Ubuntu 22.04+ ou derivados, x64 ou ARM64, com systemd.

```bash
curl -fsSL https://raw.githubusercontent.com/Merlin262/bureau/main/install.sh | sudo bash
```

O instalador baixa o binário da última release, cria o usuário de serviço `bureau` (sem login), detecta o Pi-hole e
serviços comuns, gera `/etc/bureau/bureau.json`, define a senha de acesso, instala as regras polkit e a unidade
systemd com sandbox e, opcionalmente, configura o Tailscale. Em notebooks, desativa a suspensão ao fechar a tampa.

Para reinstalar mantendo a configuração, rode o mesmo comando. Para remover: `sudo ./uninstall.sh`.

> **Forks:** instale a partir do seu repositório com `sudo bash install.sh --repo usuario/bureau`. Cada tag `v*`
> dispara o GitHub Actions, que testa, compila e publica os binários e o APK.

### Atualizações automáticas

1. Uma tag `v*` publicada no GitHub gera a release (os testes precisam passar).
2. O servidor verifica a cada ~30 minutos (`bureau-update.timer`), instala a versão nova e confirma que ela respondeu.
3. Se a nova versão não subir, a anterior é restaurada automaticamente.

O estado aparece em *Sistema → Atualizações*, com o botão **Verificar agora**. Para desativar:
`sudo systemctl disable --now bureau-update.timer`. Para forçar: `sudo /opt/bureau/update.sh --force`.

### Acesso remoto

A forma recomendada é o [Tailscale](https://tailscale.com): nenhuma porta aberta no roteador e HTTPS com
certificado válido via `tailscale serve`, o que também permite instalar o painel como PWA. Um túnel como o
Cloudflare Tunnel é uma alternativa. Na rede local, o acesso direto é `http://<ip-do-servidor>:8420`.

**Não exponha a porta 8420 diretamente na internet.**

## Configuração

Arquivo `/etc/bureau/bureau.json` — exemplo completo em [`deploy/bureau.example.json`](deploy/bureau.example.json).

| Chave | Padrão | Descrição |
|---|---|---|
| `Port` | `8420` | Porta HTTP. |
| `PasswordHash` | — | Gerado por `bureau set-password`. |
| `DataDir` | `/var/lib/bureau` | Estado persistido (histórico, apelidos, alertas, tokens). |
| `Services` | `[]` | Serviços monitorados inicialmente; depois, editáveis pela interface. |
| `AllowPower` | `true` | Permite reiniciar e desligar o servidor pela interface. |
| `Docker.Enabled` / `Socket` | `true` / `/var/run/docker.sock` | Integração com o Docker. |
| `PiHole.Enabled` / `Url` / `Password` | `false` / `http://127.0.0.1` / — | Pi-hole v6; use uma *app password*. |
| `Alerts.Enabled` | `true` | Envio de alertas por push. |
| `Alerts.DiskPercent` / `TempCelsius` / `BatteryCritical` | `90` / `85` / `20` | Limites dos alertas. |
| `ThermalShutdown.Enabled` / `Celsius` / `Seconds` | `true` / `90` / `30` | Desliga o servidor se a temperatura ficar no limite pelo tempo indicado. |
| `Push.FcmServiceAccount` | — | Conta de serviço do Firebase (push no Android). |
| `Push.WebPushSubject` | `mailto:bureau@example.com` | Contato exigido pelo Web Push. |
| `Push.NtfyUrl` / `NtfyToken` | — | Tópico do ntfy, alternativa sem Firebase. |
| `Push.Apns.*` | — | Push nativo no iPhone (chave `.p8`). |
| `HomeAssistant.Enabled` / `Url` / `Token` / `Entities` | `false` / `http://127.0.0.1:8123` / — / `[]` | Token de longa duração; `Entities` escolhe o que exibir. |
| `Jellyfin.Enabled` / `Url` / `ApiKey` | `false` / `http://127.0.0.1:8096` / — | Chave de API do Jellyfin. |
| `SaveVault.Enabled` / `Url` / `ApiKey` | `false` / `http://127.0.0.1:5780` / — | Chave do SaveVault (`SaveVault__ApiKey` em `/etc/savevault/savevault.env`). |
| `Backups` | `[]` | Lista de `{ "Name", "Unit", "MaxAgeHours" }` com os serviços systemd de backup. |
| `Terminal.Enabled` / `User` / `Port` | `false` / — / `22` | Terminal no navegador via SSH local (pede a senha do Linux). |
| `SystemUpdates` | `true` | Exibe e aplica atualizações de pacotes (apt). |
| `Telemetry.OtlpEndpoint` | — | Endpoint OTLP/gRPC para exportar telemetria. |

Para trocar a senha:

```bash
sudo BUREAU_CONFIG=/etc/bureau/bureau.json /opt/bureau/bureau set-password && sudo systemctl restart bureau
```

## Observabilidade

Com `Telemetry.OtlpEndpoint` configurado, o BUREAU exporta traces, métricas e logs via OpenTelemetry. Há um
dashboard pronto para o Grafana em [`docs/grafana-bureau.json`](docs/grafana-bureau.json). A entrega de alertas usa
uma *outbox* durável, com nova tentativa e backoff exponencial, para que um alerta disparado sem internet seja
entregue quando a conexão voltar. Detalhes em [docs/observabilidade.md](docs/observabilidade.md).

## Segurança

- Senha armazenada com PBKDF2-SHA256 (210 mil iterações); sessão em cookie `HttpOnly` e `SameSite=Strict`.
- Limite de tentativas de login por IP, proteção CSRF por cabeçalho e Content Security Policy restritiva.
- Processo sem privilégios, com `ProtectSystem=strict`; o polkit limita a escalada ao gerenciamento de unidades systemd e à energia.
- Ações só aceitam serviços da lista monitorada e nunca passam argumentos por um shell.
- O app usa um token por aparelho (só o hash é guardado), revogável em *Sistema → Aparelhos*; o CORS libera apenas as origens do app.
- Terminal desativado por padrão; quando ativo, usa SSH local com tíquete de uso único e nunca roda como root.
- Registro de acessos com alerta para IP desconhecido e para tentativas de senha repetidas.
- O desligamento remoto de PCs Windows usa uma chave SSH própria do servidor; nenhuma senha é armazenada.

## Desenvolvimento

**Requisitos:** .NET 10 SDK e Node.js 20+. O projeto roda em Windows e macOS: fora do Linux, o backend usa dados simulados.

```bash
cd server && dotnet run                 # API em http://localhost:8420 (senha de desenvolvimento: bureau)
```

```bash
cd web && npm install && npm run dev    # interface com hot reload em http://localhost:5173
```

Build de produção para Linux (requer `clang` e `zlib1g-dev`):

```bash
./build.sh && sudo ./install.sh --local dist/linux-x64
```

### Testes

```bash
dotnet test --project tests/Bureau.Tests   # servidor: xUnit
cd web && npm test                         # interface: Vitest + Testing Library
```

- **Servidor:** módulos, alertas, push e a API completa em memória (`WebApplicationFactory`). Integrações externas
  (Pi-hole, Home Assistant, Jellyfin, SaveVault, Firebase, APNs, ntfy) são testadas contra servidores HTTP locais simulados.
- **Interface:** bibliotecas, stream em tempo real, caminhos do app nativo (Capacitor simulado), componentes e telas.
- **Cobertura:** `npm run test:coverage` na interface; no servidor,
  `dotnet test --project tests/Bureau.Tests --coverage --coverage-output-format cobertura --coverage-settings tests/Bureau.Tests/coverage.settings.xml`.

A pipeline executa as duas suítes a cada push, publica o resumo de cobertura no GitHub Actions, aplica limites mínimos
e bloqueia a release se algum teste falhar.

### Estrutura

```
server/                    Backend (ASP.NET Core minimal API, Native AOT)
  Api.cs                   Endpoints REST e stream SSE
  Infra/                   Barramento de eventos, segurança, arquivos estáticos, processos
  Modules/                 Sistema, serviços, Docker, Pi-hole, rede, alertas, integrações
  Push/                    Firebase (FCM), APNs, Web Push (VAPID) e ntfy
web/                       Interface Svelte 5 + Vite
  src/lib/                 Estado, API, stream, plataforma nativa
  src/views/ · components/ Telas e componentes
  android/ · ios/          Projetos nativos (Capacitor)
tests/Bureau.Tests/        Testes do servidor
deploy/                    Atualizador e exemplo de configuração
docs/                      App móvel, observabilidade e dashboard do Grafana
.github/workflows/         CI, release e build do APK
```

### Adicionando um módulo

1. Crie `server/Modules/MeuModulo.cs` com um `RefreshAsync()` que publica o estado:
   `hub.Publish("meutopico", estado, AppJson.Default.MeuEstado)`.
2. Registre o tipo em `Models.cs` (`[JsonSerializable]`), o serviço em `Program.cs` e o laço de coleta em `Collectors`.
3. Na interface, trate o tópico em `src/lib/store.svelte.ts` e crie a tela em `src/views/`.

## Roteiro

- [x] App Android e iOS com push nativo
- [x] Integrações: Home Assistant, Jellyfin, SaveVault, backups e apt
- [x] Histórico de métricas persistido (90 dias)
- [x] Monitor de disponibilidade, visibilidade de DNS por aparelho e bloqueio por horário
- [x] Wake-on-LAN com desligamento remoto
- [x] Outbox de alertas e OpenTelemetry
- [ ] Uso de banda em bytes por aparelho (servidor como gateway da rede)
- [ ] Busca unificada nos logs

## Licença

Distribuído sob a licença MIT. Veja [LICENSE](LICENSE).
