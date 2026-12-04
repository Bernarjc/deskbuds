# DeskBuds — controle para fones QCY no Windows

**Português** · [English](README.en.md)

Controle aberto e local do **QCY Buds** no Windows, por **Bernardino JC** (deskbuds.app@gmail.com).
Derivado do [OpenQCY Desktop](https://github.com/GiorgioRafael/OpenQCY-Desktop) (MIT), reescrito para o
QCY Buds, com os defeitos do original corrigidos e recursos de PC que o app do celular não tem.

> [!IMPORTANT]
> **App independente e não oficial.** O DeskBuds não é afiliado, patrocinado, endossado nem suportado
> pela QCY ou pela Dongguan Hele Electronics Co., Ltd. "QCY" e "QCY Buds" são marcas de seus
> respectivos donos e aparecem aqui só para indicar com quais fones o app é compatível.
> Nenhum código, imagem, logo ou firmware da QCY faz parte deste projeto.

> [!WARNING]
> **Sem garantia.** Software fornecido "como está", sob a licença MIT. Use por sua conta e risco.
> O app só envia comandos observados no app oficial e confere cada mudança lendo o fone de volta,
> mas não há garantia de funcionamento em outros firmwares. Atualização de firmware está fora do escopo.

https://github.com/user-attachments/assets/fc0aad79-d209-4e1f-bcad-7467ee489f42

<p align="center"><sub>Gravado com um QCY Buds real · <a href="https://github.com/Bernarjc/deskbuds/releases/download/v0.1.1/DeskBuds-demo.mp4">baixar o vídeo (MP4)</a></sub></p>

## Download

<p>
  <a href="https://apps.microsoft.com/detail/9P6H5D128G67?referrer=appbadge&mode=direct">
    <img src="https://get.microsoft.com/images/pt-br%20dark.svg" width="200" alt="Baixar na Microsoft Store"/>
  </a>
</p>

**Recomendado: [Microsoft Store](https://apps.microsoft.com/detail/9P6H5D128G67?referrer=appbadge&mode=direct).**
Gratuito, instala com um clique, sem aviso de "Editor desconhecido" e se atualiza sozinho.
Também pelo terminal: `winget install --source msstore 9P6H5D128G67`.

Requisitos: Windows 10 (versão 2004 ou mais nova) ou Windows 11, 64 bits (x64 ou ARM64), com Bluetooth.
Interface em português e inglês: segue o idioma do Windows e pode ser trocada em *Dispositivo › Idioma*.

<details>
<summary><b>Versão portátil (ZIP, sem instalar)</b></summary>

1. Na aba **[Releases](../../releases/latest)**, baixe `DeskBuds-win-x64.zip`.
2. Extraia em uma pasta (ex.: `Documentos\DeskBuds`) e abra `DeskBuds.exe`. Não precisa instalar o .NET.

> [!NOTE]
> **Aviso "Editor desconhecido" / SmartScreen.** O ZIP não tem assinatura digital paga, então o
> Windows pode avisar na primeira execução. Clique em **Mais informações › Executar assim mesmo**.
> Para conferir que o arquivo não foi alterado, compare o SHA256 publicado na release:
> `Get-FileHash .\DeskBuds-win-x64.zip` no PowerShell.

</details>

O fone aceita um controlador por vez: com o DeskBuds conectado, o app do celular não conecta.
Para usar o celular, saia do DeskBuds pelo ícone na bandeja.

## Estado atual

O QCY Buds usa o protocolo **RCSP da Jieli** no serviço `A002`, diferente do `A001` dos modelos
suportados pelo original. Ele foi decifrado a partir de uma captura do app oficial e verificado ao
vivo: [docs/protocolo-qcy-buds.md](docs/protocolo-qcy-buds.md).

| Funciona no QCY Buds | Ainda sem captura (bloqueado) |
| --- | --- |
| Conexão, bateria E/D, nome | Modo sono, balanço, renomear |
| Presets de EQ (6) | EQ personalizado por banda |
| Gestos (toque único, duplo, triplo, 4º gesto, segurar) | Restaurar padrões, apagar pareamentos |
| Modo jogo, desligamento automático | |
| Localizar fone (bipe por áudio, como o app oficial) | |
| Bandeja, automações, atalhos, laboratório | |

## Compatibilidade

| Nível | Fones |
| --- | --- |
| Testado | **QCY Buds** (ID 6518, firmware V0.2.0.5), Jieli RCSP no serviço A002 |
| Provável, não testado aqui | Outros QCY com o protocolo padrão A001 (ex.: MeloBuds N70, validado pelo projeto original); outros QCY com chip Jieli e serviço A002 |
| Outras marcas | Não suportadas hoje. Muitas usam chips Jieli com a mesma moldura RCSP, mas os comandos de ajuste variam por fabricante; o app só conecta automaticamente a fones que se anunciam como QCY. Cada marca exige captura e mapeamento próprios. |

## Recursos

- **Visão geral:** bateria por lado e do estojo (anúncio BLE, característica, opcode ou estimativa do Windows), ajustes rápidos, seletor de fones por perto.
- **Som:** presets, EQ de 10 bandas que preserva o Q e o tipo de filtro de fábrica, curvas sugeridas, biblioteca de curvas salvas, balanço E/D.
- **Gestos:** gerados a partir do mapa que o fone informa (inclui toques em chamada); teclas não editadas nunca são sobrescritas.
- **Dispositivo:** modos, desligamento automático, renomear, reset com confirmação dupla, exportar/importar preferências.
- **Automação:** aviso de bateria baixa com histerese, modo jogo automático por programa em primeiro plano (restaura o estado ao sair), atalhos globais (Ctrl+Alt+G / Ctrl+Alt+E).
- **Laboratório:** registro TX/RX sem endereços, consultas somente leitura, modo avançado com ações personalizadas e importação de capturas btsnoop do Android.
- **Bandeja:** painel com bateria, preset, modo jogo e sono; o app continua conectado com a janela fechada.

## Correções em relação ao OpenQCY Desktop

| Defeito no original | No DeskBuds |
| --- | --- |
| Tudo preso aos vendor IDs do N70; outro modelo nunca era selecionado | Catálogo de produtos + layouts de serviço; QCY Buds reconhecido pelo vendor 6518 |
| Só procurava o serviço `A001` | Procura `A001` e `A002` e lista os serviços encontrados no diagnóstico |
| Qualquer resposta do opcode contava como sucesso | Só confirma quando o fone devolve **o valor pedido**; senão, mostra erro e volta a tela ao estado real |
| Notificações fragmentadas eram descartadas (EQ > MTU) | Remontagem de quadros com descarte de lixo e tempo limite |
| Escrita "sem resposta" acima do MTU falhava | Usa escrita longa com resposta quando o valor passa do MTU |
| EQ regravado com Q = 1,00 e tipo 0 | Preserva frequência, Q e tipo lidos do fone; limite ±6 dB do QCY Buds |
| "Noise control" enviado como `0x08`, que é **Atender chamada** | Tabela de funções do protocolo público |
| Perfil salvo pelo texto da tela (exigiu migração PT→EN) | Preferências salvas por ID, com gravação atômica, atraso e backup de arquivo corrompido |
| Cache do Windows recebia o vendor do N70 | Vendor desconhecido até o fone ou a memória local informar |
| Bateria do estojo "0%" quando não havia leitura | `0x00` = sem leitura |
| Painel da bandeja e janela em pixels físicos | Dimensionados por DPI |
| ViewModel de 1.250 linhas com conexão embutida | Conexão em `QcyConnectionManager` (testável), com reconexão e backoff |

## Estrutura

```
src/DeskBuds.Protocol   protocolo puro (.NET 10): quadros, anúncio, EQ, gestos, catálogo, btsnoop
src/DeskBuds.Device     cliente do fone, estado, gerenciador de conexão (testável sem Windows)
src/DeskBuds.Core       preferências, automações, rótulos, curvas sugeridas
src/DeskBuds.Bluetooth  GATT do Windows
src/DeskBuds.App        WinUI 3 (Windows App SDK 2.3), bandeja H.NotifyIcon
tools/DeskBuds.Probe    deskbuds-probe: scan, info, gatt, escutar, query, btsnoop
tests/DeskBuds.Tests    78 testes, incluindo bytes reais da captura do QCY Buds
```

## Compilar e executar

Pré-requisitos: Windows 10 19041+ e .NET 10 SDK.

```powershell
dotnet test tests/DeskBuds.Tests/DeskBuds.Tests.csproj
dotnet run --project src/DeskBuds.App -p:Platform=x64
dotnet run --project tools/DeskBuds.Probe -- scan
```

## Apoie o projeto

O DeskBuds é gratuito e sempre será: nenhum recurso fica bloqueado por doação.
Se ele foi útil para você, considere apoiar:

- **Pix (chave aleatória):** `0252801f-b2cf-42b2-8a3b-722af75f9b57`
  No app do seu banco: *Pix › Pagar › Chave Pix*, cole a chave e escolha o valor.
- **Ko-fi (internacional, via PayPal):** [ko-fi.com/deskbuds](https://ko-fi.com/deskbuds)

Também ajuda muito: deixar uma ⭐ no repositório, avaliar o app na [Microsoft Store](https://apps.microsoft.com/detail/9P6H5D128G67), relatar problemas e mandar capturas de outros modelos.

## Contato

**deskbuds.app@gmail.com** — dúvidas, capturas de outros modelos e parcerias.
Para problemas, prefira abrir uma [issue](../../issues/new/choose).

Privacidade: o app não coleta nem envia dados — veja a [política de privacidade](PRIVACY.md).

## Créditos

OpenQCY Desktop (GiorgioRafael, MIT) · documentação de protocolo e catálogo do
[Quicky](https://github.com/hui1601/Quicky) · [HttpKiwi/OpenQCY](https://github.com/HttpKiwi/OpenQCY).
