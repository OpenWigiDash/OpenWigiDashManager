# Vários usuários do Windows

O WinUSB abre o WigiDash em modo exclusivo. No manager oficial, quem abriu primeiro fica com o
aparelho até fechar, e a troca de usuário congela a tela. Aqui o aparelho é sempre do serviço
`OpenWigiDash`, e cada usuário roda um agente que só desenha quando o serviço deixa.

## Quem fica com a tela

| Situação | Quem desenha |
| --- | --- |
| Usuário no console, desbloqueado, com o agente aberto | O agente desse usuário |
| Sessão do console bloqueada (Win+L) | O serviço: relógio e "Sessão bloqueada" |
| Usuário no console sem o agente (ou tela de login) | O serviço |
| Sessão remota (RDP, Windows Sandbox) | Ninguém, a não ser com `OpenWigi:AllowRemoteSessions = true` ou com o WigiDash virtual ativo |
| Dois agentes na mesma sessão | O mais recente |

O serviço reavalia ao receber os avisos de sessão do Windows (logon, logoff, lock, unlock,
troca de console) e, por garantia, a cada segundo. Quem perde a tela recebe `Ownership(false)`;
quem ganha recebe `Ownership(true)` e manda o quadro inteiro de novo. A página 2 do hardware é
reservada para a tela do serviço.

## Desligar monitor pela tela bloqueada

Com a sessão do console bloqueada e o manager aberto nela, a tela do serviço mostra o botão
"Desligar monitor" no canto de baixo à esquerda. O toque nele faz o serviço mandar `TurnOffMonitors`
ao agente da sessão do console, e é o agente que desliga os monitores (`SC_MONITORPOWER`). O serviço
não consegue desligar sozinho: ele roda como LocalService na sessão 0, isolada, e a mensagem mandada
de lá não chega aos monitores do console. Criar um processo na sessão do usuário (`CreateProcessAsUser`)
exigiria LocalSystem. Por isso, sem o manager no console (tela de logon, usuário só pelo RDP), o
botão não aparece. Os monitores voltam com o mouse ou o teclado.

## Quando a conexão USB cai

Uma queda isolada (cabo, aparelho reiniciando) só reconecta. Se a conexão cai de novo antes de
ficar 30 s de pé (`OpenWigi:StableAfter`), o serviço considera que o aparelho está travado:

- a espera até a próxima tentativa dobra a cada queda (2, 4, 8, 16 s, até `ReconnectMaxInterval`, 30 s);
- a cada 3 quedas seguidas (`ResetAfterFailures`, 0 desliga) ele reseta o USB do aparelho: desliga e
  religa a porta do hub (`IOCTL_USB_HUB_CYCLE_PORT`) e, se o hub recusar, desativa e reativa o
  dispositivo no Windows. Antes disso, toda escrita bulk que falha já cancela o que ficou no pipe e
  limpa o STALL do endpoint (`WinUsb_AbortPipe` + `WinUsb_ResetPipe`), e cada abertura também limpa;
- enquanto isso o `DeviceStatus` vai com `Reconnecting = true`, e o manager mostra "Reconectando ao
  aparelho…" em vez de alternar entre conectado e "Aparelho desconectado".

Tudo vai para o Log de Eventos (fonte `OpenWigiDash`). Se o aparelho sair da lista do Windows (cabo
fora) fora dos 15 s depois de um reset, a recuperação acaba e o status volta a "desconectado".

## Canal

Named pipe `\\.\pipe\OpenWigiDash.v1`, aberto para usuários autenticados da máquina e negado
pela rede. A sessão do agente é descoberta pelo processo do outro lado do pipe, não pelo que ele
declara. Formato das mensagens em `src/OpenWigi.Ipc/IpcConnection.cs`.

## Serviço de desenvolvimento (admin uma vez só)

`scripts\Setup-DevService.ps1`, uma vez num PowerShell como administrador:

- cria `C:\OpenWigiDash\dev-service` com escrita para o seu usuário;
- registra o serviço `OpenWigiDash` rodando como **LocalService**, uma conta sem privilégios, porque a pasta é gravável;
- dá ao seu usuário o direito de iniciar e parar o serviço;
- registra a origem `OpenWigiDash` no Log de Eventos.

Depois, sem admin, `scripts\Deploy-DevService.ps1 [-AllowRemoteSessions] [-StopOfficial]` publica,
para o serviço, troca os arquivos e inicia de novo. Os ajustes da máquina ficam em
`appsettings.local.json` na pasta do serviço. Os logs vão para o Log de Eventos, em Aplicativo,
origem `OpenWigiDash`.

Com o OpenWigiDash instalado pelo instalador, o serviço de dev não pode existir junto (mesmo nome):
ver [instalador.md](instalador.md#no-pc-de-desenvolvimento).

`scripts\Install-Service.ps1` continua existindo para instalar como LocalSystem em Program Files,
mais perto do que o instalador vai fazer. Mas cada atualização com ele pede admin.

## Testar a troca de usuário

1. Serviço instalado (acima) e atualizado: `scripts\Deploy-DevService.ps1 -StopOfficial`.
2. No seu usuário: `dotnet run --project src\OpenWigi.Agent`. A tela fica com a sua cor e o seu nome.
3. Win+L: a tela vira o relógio "Sessão bloqueada". Desbloqueie: volta a sua tela. Bloqueado, o toque em
   "Desligar monitor" aparece no console do agente (quem desliga de verdade é o manager).
4. Troque de usuário (sem sair do seu) e rode o agente no outro usuário: a tela muda de cor e de nome.
5. Volte para o seu usuário: a sua tela volta, sem replugar o cabo.
6. Toque, arraste e segure na tela: os gestos aparecem no console do agente do usuário ativo.

Para remover: `scripts\Install-Service.ps1 -Uninstall`.

## Prévia e toque emulado (útil pelo RDP)

`OpenWigiAgent --preview` abre uma janela com a página que está no aparelho, a cópia que o serviço
guarda do que escreveu (o WigiDash não devolve a imagem). O mouse na janela vira toque e passa
pelo mesmo reconhecedor de gestos: clicar dá tap, segurar o botão dá long-press e arrastar dá swipe.
A prévia e o toque emulado só valem para o dono da tela, então outro usuário não vê nem mexe na
tela de quem está no console. Pelo RDP, rode o serviço com `--OpenWigi:AllowRemoteSessions=true`.

## Sem o aparelho (WigiDash virtual)

Em **Ajustes > Aparelho ativo** o manager troca entre o WigiDash de verdade (USB) e um **WigiDash virtual**,
como o "Virtual WigiDash" do manager oficial. Serve para quem não tem o aparelho, para testar o instalador
num Windows limpo (Windows Sandbox) e para desenvolver. O virtual se diz conectado e aceita os quadros, que
aparecem na prévia do manager e no `OpenWigiAgent --preview`. O mouse na prévia passa pelo mesmo
reconhecedor de gestos do aparelho real: clicar dá tap, segurar dá long-press e arrastar dá swipe.

- A troca vale na hora, sem reiniciar o serviço. Se alguém está com a tela, só ele troca; sem dono, qualquer
  usuário troca. É assim que quem entra pelo RDP ou pelo Windows Sandbox, sem o aparelho, liga o virtual.
- Com o virtual ativo, sessão remota pode ficar com a tela (não há tela física para proteger), sem precisar de
  `AllowRemoteSessions`. O console continua tendo a preferência.
- A escolha é da máquina (o aparelho é um só) e fica em `%ProgramData%\OpenWigiDash\Service\device.txt`,
  gravado pelo serviço: uma linha, `Usb` ou `Virtual`.
- Sem escolha gravada vale `OpenWigi:Device` da configuração do serviço (padrão `Usb`). Para o serviço de dev,
  `scripts\Deploy-DevService.ps1 -Virtual` grava isso; no console,
  `dotnet run --project src\OpenWigi.Service -- --OpenWigi:Device=Virtual`.
- O serviço continua procurando o WigiDash de verdade, e a lista mostra se ele está ligado.

## Testar com outro usuário sem instalar nada nele

`scripts\Deploy-DevManager.ps1` (sem admin) publica o manager em `C:\OpenWigiDash\dev-manager`, copia os
widgets do usuário atual para `C:\OpenWigiDash\dev-widgets` e cria `C:\OpenWigiDash\Abrir OpenWigiDash (teste).cmd`.
No outro usuário do Windows basta abrir esse atalho: o serviço de dev já é da máquina, e layout e configurações
ficam no `%APPDATA%` de cada um. Depois é trocar de usuário no console (Win+L, "Trocar usuário") e ver a tela
do aparelho passar de um para o outro.

## Vários dispositivos

O serviço cuida de mais de um dispositivo ao mesmo tempo (`DeviceFleet`):

- **O principal**: o "Aparelho ativo" de sempre (a WigiDash no USB ou a virtual). O agente fala com ele sem
  envelope, como antes.
- **Cada WigiDash a mais no USB**: `usb-1`, `usb-2`... Cada `DeviceHost` fica com um aparelho (`UsbClaims`) e volta
  para o mesmo depois de uma queda ou de um reset.
- **WigiDash virtuais a mais**: `virtual-1` a `virtual-4`, pedidas com `SetExtraVirtualDevices` e gravadas em
  `%ProgramData%\OpenWigiDash\Service\virtual-devices.txt`. Servem para testar vários dispositivos sem os aparelhos.

Cada dispositivo tem o seu `SessionBroker`, com a mesma regra de posse, a sua tela do serviço e a sua prévia. O
agente recebe a lista em `DeviceList` (ao conectar e quando muda) e fala com um dispositivo a mais pelo envelope
`ForDevice(chave, mensagem)`, nos dois sentidos.
