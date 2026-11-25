# Action sheet — estilo visual reutilizável

Especificação canónica da folha de ações (modal centrado) usada em
`Definições › Listas de reprodução` ao selecionar uma fonte. Serve de base para
replicar o mesmo padrão noutras janelas. Referência vetorial:
`mockups/settings-playlist-source-menu.svg`.

## 1. Espaço de coordenadas

- A app desilha a UI num canvas lógico de **1920 × 1080**; `1 unidade = 1 px`.
- O painel de definições ocupa 5 %–95 % do canvas: `x=96, y=54, w=1824, h=1026`.
- A folha é centrada nesse painel: **480 × 520 px**, o que resulta em
  `x=768, y=307` no canvas (posição relativa `672, 253` dentro do painel).

## 2. Tokens

| Token | Valor | Uso |
| :--- | :--- | :--- |
| `AppBackgroundBrush` | `#05080A` | Fundo do frame |
| `SidebarBrush` | `#121A1C` | Barra lateral |
| `SurfaceBrush` | `#121A1E` | Superfícies |
| `SurfaceHoverBrush` | `#1C262A` | Hover genérico |
| `AccentBrush` | `#52DBC8` | Ícones ativos, texto de destaque |
| `AccentSoftBrush` | `#2152DBC8` (12,9 % de acento) | Fundo do botão ativo/fechar |
| `AccentHoverBrush` | `#6FF8E4` | Hover de acento sólido |
| `AccentPressedBrush` | `#004F46` | Pressed |
| `DimTextBrush` | `#6D7A75` | Ícones desativados |
| `MutedTextBrush` | `#A7B3AE` | Texto secundário/desativado |
| `TextBrush` | `#F1F5F3` | Texto primário |
| `SheetDividerBrush` | `#14FFFFFF` (8 %) | Divisores internos |
| `SheetScrimBrush` | `#A8000000` (66 %) | Véu sobre o painel, não cobre a barra lateral |
| Gradiente da folha | `#162024 → #10171B` (vertical) | Fundo da folha |
| Borda da folha | `#1FFFFFFF` (12 %), 1 px, `rx=24` | Borda suave (substitui acento 1 px / `rx=20`) |
| Sombra da folha | `dx=0, dy=18, blur=28, #000 @55 %` | Profundidade sem borda pesada |
| Dividir conteúdo | `padding=24` | Margem interna da folha |

## 3. Recursos XAML reutilizáveis (em `App.xaml`)

| Chave | Aplicação |
| :--- | :--- |
| `SettingsSheetBorder` | Contentor da folha: gradiente, borda suave, `rx=24`, sombra |
| `SheetScrimBrush` | Véu de fundo |
| `SheetDividerBrush` | Linhas de 1 px |
| `SheetEyebrowText` | 11 px, bold, acento, altura 15 |
| `SheetTitleText` | 22 px, semi-bold, `TextBrush`, altura 29 |
| `SheetSubtitleText` | 12 px, `MutedTextBrush`, altura 17, ellipsis |
| `SheetActionButton` | Linha plana transparente, `rx=12`, padding `18/0/12/0` |
| `SheetActionIcon` | Path 16 × 16, stroke 1.8, pontas redondas |
| `SheetActionText` | 13 px, `MutedTextBrush`, ellipsis |
| `SheetActionValue` | 12 px, alinhado à direita, `MutedTextBrush` |
| `SheetCloseButton` | 150 × 36, `rx=18`, fundo `AccentSoftBrush`, borda `#4D52DBC8`, ícone/texto `AccentBrush` |

Os tons do `SheetCloseButton` são deliberadamente idênticos ao botão Settings
ativo da barra lateral (`NavButtonActive`): fundo acento-suave + glifo em acento.

## 4. Estrutura e geometria interna

```
folha (480 × 520, padding 24 → área útil 432 × 472)
├─ cabeçalho                         ≈ 68 px
│  ├─ eyebrow        y=24, h=15, 11 px, acento, letter-spacing 1.4 (SVG)
│  ├─ título         y=43, h=29, 22 px
│  └─ subtítulo      y=74, h=17, 12 px
├─ divisor           margin-top 10, h=1
├─ lista             margin-top 10, 8 linhas × (36 + 4) = 320 px
│  ├─ ícone 16 px em x=42 relativo à folha (gutter de 30 + padding 18)
│  ├─ texto em x=72 relativo à folha
│  ├─ valor opcional alinhado a x=444 relativo à folha
│  └─ divisor de 1 px centrado no gutter de 4 px
├─ divisor           margin-top 6, h=1
└─ Fechar            margin-top 12, 150 × 36, alinhado à direita
```

A linha ativa recebe fundo `AccentSoftBrush` e borda `#47` de acento (`rx=12`),
ícone e seta em `AccentBrush`; as restantes ficam transparentes com texto
`MutedTextBrush` e ícone `DimTextBrush` — **sem opacidade 0,55**, que era o que
escurecia a lista.

## 5. Estados

| Estado | Fundo da linha | Borda | Texto/ícone |
| :--- | :--- | :--- | :--- |
| Normal ativa | transparente | transparente | `TextBrush` / `AccentBrush` |
| Normal inativa | transparente | transparente | `MutedTextBrush` / `DimTextBrush` |
| Hover | `AccentSoftBrush` | transparente | inalterado |
| Foco de teclado | `AccentSoftBrush` | `AccentBrush` 1 px | inalterado |
| Pressed | `#2E52DBC8` | transparente | inalterado |
| Desativada | transparente | transparente | `MutedTextBrush` / `DimTextBrush` |

## 6. Checklist para replicar noutra janela

1. Usar `SettingsSheetBorder`, `SheetScrimBrush` e a grelha de 5 linhas
   (cabeçalho, divisor, lista, divisor, fechar) — **não** recriar bordas à mão.
2. Manter `Width=480`, `Height=520`, centrado no contentor pai.
3. Construir cada ação com o padrão de `AddPlaylistSheetItem`: `Grid` com linha
   de 36 px + gutter de 4 px, `SheetActionButton` na linha 0, divisor na linha 1.
4. Ícones vêm de `OwnTVIcons` (24 × 24, renderizados a 16 px); adicionar novos
   glifos ao mesmo catálogo em vez de os embutir na view.
5. Ações sem handler ficam `IsEnabled=False` com cores próprias — nunca aplicar
   `Opacity=0.55` ao botão inteiro.
6. Fechar sempre com `SheetCloseButton` e o glifo `OwnTVIcons.Close`.
7. Se uma imagem de referência for atualizada, atualizar também
   `mockups/settings-playlist-source-menu.svg` e esta tabela.

## 7. Diferenças conhecidas SVG ↔ WPF

- `letter-spacing` do eyebrow não tem equivalente direto em `TextBlock`; o SVG
  usa 1,4 px, a app usa o espaçamento nativo da fonte.
- A sombra no SVG é `feDropShadow`; em WPF é `DropShadowEffect` com os mesmos
  valores de deslocamento/desfoque/opacidade.

## 8. Variante árvore (seleção de fonte no guia)

Referência: `mockups/epg-channel-source-menu.svg`; implementação:
`Views/ChannelChoiceWindow.xaml(.cs)`. Reutiliza `SettingsSheetBorder`,
`SheetDividerBrush`, `SheetEyebrowText`, `SheetTitleText`, `SheetSubtitleText`,
`SheetActionIcon` e os tokens de cor da secção 2.

- Janela sem chrome (`WindowStyle=None`, `AllowsTransparency=True`), `520 × 560`
  com `Margin=20` → folha visível de `480 × 520`, centrada no owner.
- Sem rodapé: o único botão de saída é o X de 36 × 36 no canto superior
  direito (`SheetIconCloseButton`, `OwnTVIcons.Close`, 14 px), com `Esc` como
  alternativa. `DialogResult=false` em ambos os casos.
- Árvore `Fonte › Categoria › Canal`, expandida por defeito. Linhas de 33 px,
  `rx=10`, altura de passo 20 px por nível e guia vertical de 1 px
  (`SheetDividerBrush`). Nós `Fonte`/`Categoria` alternam
  `OwnTVIcons.ChevronDown`/`ChevronRight` e mostram a contagem de filhos;
  `Recolher tudo`/`Expandir tudo` usa `OwnTVIcons.ChevronUp`/`ChevronDown`.
- Folhas **não** têm rádio: `SheetTreeButton` com seta `ChevronRight` e clique
  executa a ação (`DialogResult=true` + `SelectedChannel`).
- Novos recursos em `App.xaml`: `SheetIconCloseButton`, `SheetTreeButton`,
  `SheetLinkButton`. Novos glifos em `OwnTVIcons`: `ChevronUp`.
- Textos em `Strings*.resx`: `Guide.ChooseEyebrow`, `Guide.ChooseSubtitle`
  (formato `{0}` variantes, `{1}` fontes), `Guide.ChooseTreeCaption`,
  `Guide.CollapseAll`, `Guide.ExpandAll`.
- Scrollbar vertical: `SheetScrollBarThumb`, `SheetScrollBar`,
  `SheetScrollViewer` em `App.xaml`. Track `#FFFFFF` @18 %, thumb
  `#52DBC8`, espessura `5.4 px`, `rx=2.7`, sem setas — mesma receita da
  barra horizontal `barra-scroll-keep-watching` da home, rodada 90°.
  Só aparece quando `ScrollableHeight > 0`. Na home, `RecentList` usa
  `VirtualizingPanel.ScrollUnit=Pixel` e cada notch da roda desloca um cartão.
- Deslocação com roda do rato: `PreviewMouseWheel` marca o evento como
  tratado, define um alvo (36 px por notch) e um `DispatcherTimer` a 16 ms
  aproxima `VerticalOffset` do alvo com fator `0.28` (ease-out). Arrastar
  o thumb ou usar o teclado sincroniza o alvo em `ScrollChanged`.

## 9. Pagina do guia EPG

Referencia vetorial: `mockups/epg-guide-page.svg`; implementacao:
`Views/GuideView.xaml(.cs)`. Reutiliza os tokens da seccao 2 e os acabamentos
da folha, sem introduzir novos componentes na barra lateral.

- Barra de ferramentas: botoes de 32 px de altura, `rx=8` (`GuideToolButton`),
  estado ativo em `AccentSoftBrush` + borda `#4D52DBC8` + texto `AccentBrush`
  (`GuideToolButtonActive`). `Agora` usa `rx=16` (`GuideToolPillButton`).
  Os campos de data, categoria e pesquisa usam o mesmo fundo `SurfaceBrush`,
  borda `#14FFFFFF`, `rx=8` e altura 32 px. `Atualizar` fica alinhado a
  direita, usa o glifo `OwnTVIcons.Refresh` (14 px) e o rotulo curto
  `Guide.RefreshShort`.
- Nomes apresentados usam `ChannelDisplayName`: removem sufixos finais
  `HD/FHD/UHD/4K/SD/HEVC/H264/AV1/720p/1080p/PT/BR/EN/VIP` e escolhem o nome limpo
  mais curto entre as variantes; pesquisa, tooltip e variantes mantem os nomes
  brutos do catalogo.
- Logotipo do canal occupies a first 46 px gutter (imagem 42 × 30) antes do
  nome, vindo da primeira variante com URL; quando o URL falha,
  `ChannelLogoFallback` mantem o monograma com o nome limpo.
  A linha selecionada nao tem barra de acento de 4 px: usa apenas fundo
  `AccentSoftBrush`, logotipo e texto em `AccentBrush`.
- Scroll vertical unico na margem direita da pagina (`PageVerticalScrollBar`),
  ligado por code-behind aos dois scrollers sincronizados de `ChannelList` e
  `RowList`. Track `#FFFFFF` @18 %, thumb `#52DBC8`, 5,4 px, `rx=2.7`, sem
  setas — `GuideScrollBarVertical`.
- Scroll horizontal da grelha usa `GuideScrollBarHorizontal` com a mesma
  receita, aplicado ao `TimeScroll` atraves de um estilo implicito de
  `ScrollBar` nos seus recursos.
- Roda do rato na pagina: cada notch avanca exatamente uma linha de canal
  (54 px) com `DispatcherTimer` de 16 ms, fator `0.28`, alvo re-limitado a cada
  tick. `ChannelList` e `RowList` usam `VirtualizingPanel.ScrollUnit=Pixel` para que
  os offsets estejam em pixels e um notch nao salte varios canais. Com `Shift`
  pressionado, a roda desloca a grelha horizontalmente (120 px por notch) usando
  a mesma animacao.
