# Host de plugins

`OpenWigi.Host` roda dentro do agente de cada usuário. Carrega os widgets, monta a tela e entrega os
toques. Quem fala com o aparelho é o serviço; o host só manda pixels pelo `IDisplaySink`.

## Onde ficam as coisas

| O quê | Onde |
| --- | --- |
| Plugins | `%LOCALAPPDATA%\OpenWigiDash\Widgets\<pasta>\` (uma pasta por plugin) |
| Layout | `%APPDATA%\OpenWigiDash\layout.json` |
| Configurações e arquivos de cada instância | `%APPDATA%\OpenWigiDash\instances\<id>\` |
| Relatórios de erro do manager | `%LOCALAPPDATA%\OpenWigiDash\logs\erro-AAAAMMDD-HHMMSS.txt` |

Tudo fica no perfil do usuário do Windows, então cada pessoa da casa tem o próprio painel.

## Carregamento

- A DLL de entrada é a de `plugin.json` (`{ "entry": "Meu.dll" }`). Sem esse arquivo, vale a DLL com o nome da pasta.
- Os widgets vêm do atributo `[assembly: OpenWigiWidget(typeof(...))]`.
- Cada plugin ganha um `AssemblyLoadContext` colecionável. O contrato, o Blazor e o MudBlazor vêm do host (`OpenWigiSdk.SharedAssemblies`); o resto das dependências vem da pasta do plugin.
- Plugin quebrado vira um item em `PluginErrors` e não impede os outros de carregar.

`scripts\Deploy-Widget.ps1 [-Project caminho.csproj]` compila e instala um widget, com backup do anterior.

## Tela

- **Grade:** 10x8 meias células com 4 px de espaço entre elas e a mesma folga até a borda da tela (5 px nas laterais, 4 px em cima e embaixo; colunas de 97 px, linhas de 69 e 70 px alternadas). Toque na folga da borda vai para o widget da borda. O `layout.json` da grade 5x4 é convertido na primeira abertura (posição e tamanho dobram, nada muda de lugar) e ganha `"grid": 2`.
- **Moldura:** cada página tem a sua (`LayoutPage.Frame`): respiro, borda, cantos e cores. O compositor pinta fundo, borda e canto arredondado (com suavização) ao montar a página, e corta de novo o canto do conteúdo depois de cada quadro do widget. Tela cheia fica sem moldura. Trocar a moldura chama `OnSizeChangedAsync` nos widgets cuja área mudou e redesenha a página.
- **Primeira execução:** sem layout, o host põe um de cada widget instalado na primeira posição livre.

## Quando algo dá errado

O manager não pode sumir sem dizer nada. O que dá para contornar é contornado, e a pessoa fica sabendo:

- **Layout que não abre** (de uma versão mais nova do OpenWigiDash, ou com defeito): vai para `backups\ilegivel-AAAAMMDD-HHMMSS.json`, o host começa com um layout vazio e `DashboardHost.LayoutProblem` diz o que houve e onde ficou o arquivo. O manager mostra isso numa janela ao abrir e num aviso no topo da janela principal.
- **Widget fora da grade** no layout: sai do layout; o resto abre.
- **Widget que não sobe** (erro ao criar, tamanho que não cabe mais): a posição fica vazia; os outros seguem.
- **Plugin com defeito** (`plugin.json` ruim, DLL que não carrega): vira um item em `PluginErrors`.
- **Erro numa tela do manager:** a tela mostra o erro com "Tentar de novo"; o resto da janela segue.
- **Qualquer outro erro inesperado:** o relatório vai para a pasta de logs, um balão na bandeja avisa (um por minuto, no máximo) e o manager continua rodando.
- **Erro que impede abrir, ou que o .NET não deixa segurar** (numa thread de fundo): janela de erro com a mensagem e o caminho do relatório, e o manager fecha.
- **Páginas do hardware:** o compositor usa as páginas 0 e 1. A página que está na tela vive numa delas, e a próxima é montada inteira na outra antes da troca. A página 2 é do serviço.
- **Envio:** a cada ~33 ms vão ao aparelho só as linhas que mudaram, uma escrita por faixa: dois widgets longe um do outro não levam as linhas do meio. Faixas a menos de 8 linhas uma da outra vão juntas. Quadro empurrado com região suja manda menos ainda.
- **Repouso:** widget fora da página visível, ou com a tela em outra sessão, recebe `OnSleepAsync`. Na volta recebe `OnWakeAsync` e `RenderAsync(Resumed)`.

## Toques

| Gesto | Para onde vai |
| --- | --- |
| Swipe para os lados, fora de tela cheia, com mais de uma página | Troca de página (para a esquerda = próxima) |
| `PressStarted` | Widget sob o dedo, que fica marcado como alvo. Vale a célula com a moldura e até 2 px além dela (metade do espaço da grade); se dois servem, o mais perto |
| `PressProgress`, `LongPress`, `PressEnded` | O alvo marcado no `PressStarted`, mesmo que o dedo saia dele |
| Tap, swipe vertical | Widget sob o ponto, pela mesma regra |
| Double tap | Só se o toque anterior foi no mesmo widget; dois botões pequenos vizinhos recebem cada um o seu tap e nenhum double tap |

X/Y chegam relativos à área de conteúdo e presos dentro dela.
| Qualquer gesto em tela cheia | O widget em tela cheia |

As coordenadas chegam relativas ao widget.

## Página Conexões

Tudo o que liga este PC a outras telas fica numa página só, **Conexões** (`Components/Pages/Conexoes.razor`), em
duas partes:

- **Este PC projeta** (ele roda os widgets e desenha): Dispositivos USB, Dispositivos virtuais (janelas nos
  monitores), Dispositivos na rede (qualquer aparelho com navegador). Cada linha abre o editor no perfil do dispositivo
  (**Editar widgets**) e tem um lápis para renomear. Os formulários de adicionar só abrem no botão. No fim, recolhida,
  fica **Emuladores de WigiDash (para testes)**: as WigiDash simuladas pelo serviço (no código, `DeviceKind.Virtual`).
- **Este PC exibe** (outro PC desenha, este só mostra): as telas de outros PCs, cada uma numa janela.

Os dois papéis valem ao mesmo tempo. As janelas ficam em `manager.json` como uma lista de `ScreenWindow` (id, tipo,
nome, alvo, ligada, camada, lugar), e o `App` abre uma `MonitorWindow` para cada uma que estiver ligada.

## Janelas nos monitores

Uma `ScreenWindow` é uma janela sem borda presa a um ponto de um monitor (`src/OpenWigi.Manager/MonitorWindow.cs`).
O que ela mostra vem do tipo (`ScreenWindowKind`):

- **Espelho** (`Mirror`, o "Espelhar numa janela" de uma WigiDash USB ou virtual): a prévia que o serviço manda
  daquele dispositivo (`PreviewFrame`, em `ForDevice` para os a mais), com a proporção da WigiDash. O toque vira
  `EmulatedTouch` no aparelho. Só tem imagem enquanto este usuário está com a tela dele.
- **Dispositivo virtual** (`Monitor`): um dispositivo do manager (`LocalDevice`), com perfil `Monitor` preso à janela
  (`monitor-<id>`), a tela do tamanho da janela em pixels físicos e painel próprio com os plugins do principal. O
  toque passa pelo mesmo reconhecedor de gestos da WigiDash virtual. Mudar o tamanho refaz a grade (widget que não
  couber sai; a cópia do layout fica em `backups`). Pode haver vários monitores.
- **Tela de outro PC** (`Remote`): este PC vira um dispositivo pareado do outro. O alvo é o link de pareamento de lá
  (Conexões > Dispositivos na rede > Mostrar QR e link). A `RemoteScreenSource` abre o mesmo WebSocket da página do navegador, com
  a tela do tamanho da janela; os widgets rodam no outro PC, e daqui só sai o toque. Cai e volta sozinha.

Em comum:

- **Sem roubar foco:** `WS_EX_NOACTIVATE` + `MA_NOACTIVATE`, fora da barra de tarefas e do Alt+Tab (`WS_EX_TOOLWINDOW`).
  O clique ou o toque vira toque, e o teclado continua na janela em que a pessoa estava.
- **Camada:** sempre por cima, normal, ou atrás de todas as janelas (o `WM_WINDOWPOSCHANGING` devolve a janela ao fundo).
- **Lugar:** gravado pelo caminho do monitor no Windows e relativo ao canto dele, em pixels físicos. Monitor
  desligado: a janela some e volta quando ele volta (`DisplaySettingsChanged`).
- **Mover e ajustar** só no modo de edição, uma janela por vez (`ManagerSettings.EditingScreenWindow`; automático na
  primeira vez).
- **Atalhos:** Ctrl + arrastar move a janela e Ctrl + roda do mouse muda o tamanho (o lugar é gravado quando a roda
  para). O Ctrl é lido com `GetAsyncKeyState`, porque a janela nunca tem o foco do teclado.
- **Menu do botão direito** na própria janela: mover e ajustar, mostrar borda da janela, cantos arredondados (Windows 11, pelo DWM) (moldura do Windows, como a prévia: barra de título, bordas e X, que desliga a janela), camada, editar widgets (abre o editor no perfil que a
  janela mostra; não aparece numa tela de outro PC), abrir Conexões e fechar a janela, com ícones da fonte do Windows (Segoe Fluent Icons). O toque longo não abre o menu,
  porque ele é o long-press do painel.

## Perfis por dispositivo

Cada dispositivo (WigiDash, janela no monitor, celular) mostra um perfil: páginas e widgets numa grade do tamanho da
tela dele. A lista fica em `profiles.json` na pasta de dados (`ProfileStore`). Sem o arquivo há um só perfil, o da
WigiDash, que continua usando o `layout.json` e a pasta `instances` da raiz. Os outros ficam em `profiles/<id>/`.

- WigiDash: sempre a grade 10x8 em 1016x592.
- Monitor e celular: a grade sai da tela (`Width` x `Height`). Sem `Columns` e `Rows`, entram as células que cabem
  com o tamanho das da WigiDash (1280x400 dá 12x5).
- Monitores, celulares e outros PCs podem ter a grade escolhida em Conexões (**Grade**: automática ou colunas x
  linhas). A escolhida fica quando a tela muda de tamanho ou o celular gira; as células esticam. Ela fica na
  `ScreenWindow` (monitor) ou no `NetworkPairing` (aparelho na rede) e vai para o perfil quando o painel abre.
- Um dispositivo pega o perfil ligado ao id dele (`DeviceId`, `ProfileStore.Match`), de qualquer tipo. Sem nenhum,
  ganha um perfil novo vazio (`ProfileStore.Resolve`). Perfil sem id fica guardado na biblioteca: dispositivo novo
  não pega sozinho. Ids: `principal` (a WigiDash principal), o id de hardware (as outras do serviço),
  `monitor-<id>` (dispositivo virtual) e o id do pareamento (aparelho na rede).
- `profiles.json` e as pastas ficam sempre em `%AppData%\OpenWigiDash` (`ManagerPaths.Data`), qualquer que seja o
  perfil da principal. A principal abre com a pasta do perfil dela (`ProfileStore.ResolvePrimary`): o original, com os
  dados na raiz, enquanto ele estiver nela.

### Biblioteca de perfis

Como no Stream Deck, o perfil não é preso ao dispositivo. Na página **Perfis** (e no seletor **Perfil** de cada
dispositivo em Conexões) dá para:

- **Usar em** outro dispositivo (`ProfileStore.Assign`): o perfil que estava lá fica guardado; se o perfil vinha de
  outro dispositivo, esse ganha um perfil novo vazio. O perfil passa a ter o tipo, a tela e a grade do dispositivo,
  e widget que não couber sai da página (a cópia automática de antes de abrir guarda tudo). O painel do dispositivo
  abre de novo (`ProfileLibrary.Reassigned`); na WigiDash principal, o manager fecha e abre de novo.
- Criar um perfil vazio, **duplicar** (layout, widgets conhecidos e instâncias), renomear e excluir (só perfil
  guardado; o original, com os dados na raiz, não sai).
- **Exportar** e **importar** um `.zip`: o mesmo formato da cópia do layout (`LayoutArchive`), com `profile.json`
  (nome, tipo, tela e grade) a mais. Uma cópia de layout sem `profile.json` também entra, como perfil da WigiDash.

Renomear um dispositivo renomeia o perfil dele só se o perfil ainda tem o nome antigo do dispositivo.

Os plugins carregam uma vez só (`SharedPlugins`) e todos os painéis usam o mesmo catálogo
(`DashboardOptions.SharedPlugins`). Por isso a conta de um plugin, como a do Discord, vale para todos os
dispositivos; as instâncias e as configurações delas são de cada perfil.

## Vários dispositivos no manager

O `AgentClient` abre um painel (`DashboardHost`) para cada dispositivo a mais que o serviço lista, com o perfil
dele (`ProfileStore.Match` pelo id do aparelho; dispositivo novo ganha um perfil só dele). Os painéis a mais usam os
plugins do principal (`DashboardHost.Plugins`) e mandam os pixels em `ForDevice`. A página **Conexões** lista
todos, abre o editor no perfil de cada um e liga até quatro WigiDash virtuais a mais para teste. No editor, o seletor
**Dispositivo** troca o perfil que está sendo editado.

## Celular e outro PC na rede

Com **Deixar celulares e outros PCs da rede serem dispositivos** (página Conexões), o manager abre um servidor
só em `127.0.0.1`, numa porta livre (`NetworkDevices`), e conta ao serviço qual é e os links dele (`NetworkEndpoint`,
com o SHA-256 de cada código). Quem atende a porta 47800 na rede é o serviço (`NetworkGateway`, uma porta para a
máquina): ele lê a linha do pedido, acha o manager dono do código `t` e passa a conexão inteira para ele, byte a byte.
Assim dois usuários do Windows com o manager aberto têm cada um os seus aparelhos, sem brigar pela porta. Pedido sem
código (ícones) vai para o manager da sessão do console; link que nenhum manager atende (dono fechado, aparelho
esquecido) recebe 503 e a página tenta de novo. O instalador cria a regra do Firewall para a 47800 (só rede local) no
executável do serviço; a porta muda em `OpenWigi:NetworkPort` no `appsettings.local.json` do serviço (negativo
desliga). **Parear dispositivo** cria um código e mostra o QR com o link
`http://<ip-do-pc>:47800/?t=<código>`. A página que abre é só HTML e JavaScript: um canvas do tamanho da tela de lá e
um WebSocket (`/ws?t=&w=&h=`).

- **PC → aparelho:** as linhas da página que mudaram (`PageBuffer.TakeDirty`), com um cabeçalho de 8 bytes (topo,
  linhas, largura e altura em u16 little-endian) e os pixels em RGB565.
- **Aparelho → PC:** os toques em texto (`d x y` enquanto o dedo está na tela, `u x y` ao soltar). Eles passam pelo
  mesmo reconhecedor de gestos da WigiDash virtual.
- **Perfil:** cada aparelho pareado tem um perfil `Phone` próprio, com a grade do tamanho da tela. Ao girar o
  aparelho, a página reconecta com o tamanho novo.
- **Segurança:** sem o código, o servidor recusa. Esquecer o aparelho invalida o código. A conexão é HTTP sem
  criptografia: é para a rede de casa.

- **PC bloqueado:** com a sessão bloqueada (ou fora do console, na troca de usuário), cada aparelho na rede, seja
  navegador ou outro PC pelo manager, mostra a tela de bloqueio (relógio, data, cadeado; `LockScreenRenderer`) e os
  toques são descartados, como na WigiDash. Em Conexões, "Com o PC bloqueado, continuar mostrando o painel (sem toque)"
  (`NetworkPairing.ShowWhenLocked`) deixa o painel à mostra, ainda sem toque. O App avisa pelo `SessionSwitch` do Windows.

## Ainda não

A central de ações e gatilhos (fase 7) só registra em log, e a tela de configurações em Razor chega na
fase 5.
