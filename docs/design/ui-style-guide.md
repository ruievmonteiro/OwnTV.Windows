# OwnTV Windows — Especificação de UI

Documento canónico do estilo visual da aplicação. Define os tokens, a tipografia,
a geometria, os componentes e as regras de composição a usar nos **ecrãs futuros**.

- **Fontes de verdade**, por ordem: `src/OwnTV.Desktop.App/App.xaml` (tokens e estilos),
  este documento, `docs/design/action-sheet-style.md` e os mockups em `mockups/`.
- **Superfícies de referência**: shell e Home, HUD do player, Guia EPG, Definições
  e folhas de ações. Os ecrãs de funcionalidades mais recentes (hub Mais, Desporto,
  Downloads, Sincronização local, detalhe de VOD) **não** são normativos: quando
  divergirem deste documento, este documento vence.
- **Regra de manutenção**: ao mudar um token em `App.xaml`, atualizar a tabela
  correspondente aqui e o mockup de referência (`mockups/style-guide-board.svg`).

Versão 1 — 30/11/2026.

---

## 1. Princípios

1. **Um único palco escuro.** O conteúdo é o protagonista; a moldura recua. Fundo
   quase preto, superfícies a 4–8 % de branco, sem gradientes decorativos no
   interior das páginas.
2. **O acento é sinal, não decoração.** O acento marca o estado ativo, a seleção, o
   foco e a ação primária. Fora disso, usa texto e superfícies neutras.
3. **Camadas por superfície, não por sombra.** A separação faz-se com preenchimentos
   e bordas de 1 px a 8–16 % de branco. Sombra só em elementos flutuantes (folhas,
   tooltips, popups).
4. **Geometria calma.** Cantos entre 6 e 24 px, grelha base de 4 px, linhas de 1 px.
   Nada de cantos vivos nem de raios aleatórios.
5. **Hierarquia curta.** No máximo três níveis tipográficos por bloco: título,
   corpo, metadado.
6. **Movimento discreto.** Sem animações decorativas. Só há animação onde há
   feedback físico: scroll com easing, toast, auto-hide do player.
7. **Tudo localizável e acessível.** Nenhum texto literal nas views; tudo em
   `Strings*.resx`. Ícones sem texto têm nome de automação e tooltip.

---

## 2. Espaço de coordenadas e escala

- A UI é desenhada num **canvas lógico de 1920 × 1080**, onde **1 unidade = 1 px**.
- A janela abre a **1280 × 800** (`MinWidth=900`, `MinHeight=600`) e o canvas é
  envolvido por um `Viewbox` (`Stretch=Uniform`). O canvas real é recalculado para
  manter a proporção e o `ShellMetrics` publica `Width`/`Height` para os bindings.
- **Posições do shell** (barra de título, rail, painéis de topo) usam frações do
  canvas via `FractionConverter`/`RatioMarginConverter`: as frações foram extraídas
  da especificação de 1920 × 1080. **Dentro de cada página**, a composição usa
  píxeis absolutos.
- **Escala da interface**: 80 %–150 % (`ui_scale`). O canvas lógico diminui/aumenta
  (`ShellSurface.Width = largura / escala`), pelo que nenhum layout deve depender de
  um tamanho fixo de janela.
- **Escala de popups**: 80 %–150 % (`popup_size`); as folhas de 480 × 520 escalam
  em conjunto (`SettingsView.ApplyPopupScale`).
- **Densidade do guia**: 70 %–140 % (`guide_density`), aplicada à altura de linha
  base de 54 px.

### Métricas do shell (canvas 1920 × 1080)

| Zona | Posição | Tamanho | Notas |
| :--- | :--- | :--- | :--- |
| Barra de título | `0,0` | `1920 × 54` | transparente (`Fundo-App` à vista), sem hairline; relógio em `28,64` a 16 px/700 `#E8EFEC` |
| Rail de navegação | `14,248` | `70 × 583` | `#F0121A1E`, borda `#12FFFFFF` 2 px no SVG (= 1,48 em px de shell), `rx 36` |
| Logótipo | `31,5,265,4` | `35 × 30` | `marca-owntv`: pastilha `#F5EDDA`→`#EADDC0` + barra `#CEBB99`→`#9F9279` + glifo `AccentBrush` |
| Botões de navegação | `25,17` (x) | `48 × 49,3` | passo vertical ≈ 49–53 px |
| Avatar | `30,779,6` | `38 × 38` | gradiente `#B35C` → `#5F7A` (iniciais) |
| Região de conteúdo | `96,54` | `1824 × 1026` | 5 %–95 %; usada por Guia, Definições, etc. |
| Home | `0,54` | `1920 × 595,1` (hero) | full-bleed, atrás do rail |
| Toast de progresso | `729,6,988,2` | `460,8 × 59,4` | `rx 20`; canto inferior central |

Regra: a Home é a única página **full-bleed**. Todas as outras vivem na região
`96,54 1824 × 1026`, com margem interna de 24 px.

### 2.1 Conversão SVG (1920 × 1080) → shell WPF

O SVG de design e o `ShellSurface` **não partilham o mesmo canvas**. Copiar valores
do SVG para o XAML sem converter produz erros de posição, raio e gradiente.

| Espaço | Dimensão | Regra |
| :--- | :--- | :--- |
| SVG desktop | `viewBox="0 0 1920 1080"` | 1 unidade = 1 px de design |
| `ShellSurface` | base `1280 × 800`, ajustado por `ApplyScale` ao aspecto da janela | ≈ `1422 × 800` numa janela 16:9 |
| `ShellViewbox` | `Stretch="Uniform"` | 1,35× numa janela 16:9 (`1920/1422 = 1080/800`) |

1. **Posições/ dimensões:** sempre por fração de `ShellMetrics` + `FractionConverter`
   — `x`/`width` ÷ **1920**, `y`/`height` ÷ **1080**. Nunca colar px do SVG em
   `Canvas.Left/Top/Width/Height`.
2. **Valores escalares** (`CornerRadius`, `BorderThickness`, `StrokeThickness`,
   sombras, offsets): ÷ **1,35** (ex.: `rx 36` → `26,67`; `stroke-width 2` → `1,48`).
3. **`FontSize`:** `FractionConverter` sobre `Height` com `fontSize / 1080`
   (16 px → `0,0148148`).
4. **Gradientes `userSpaceOnUse`:** converter para o espaço relativo da caixa —
   centro `((cx − rect.x)/rect.w, (cy − rect.y)/rect.h)`, raio `rx/rect.w`,
   `ry/rect.h`, aplicando primeiro o `gradientTransform`. Não assumir
   `Center="0.5,0.5"` nem `Radius=0.55`. Nos radiais, `GradientOrigin` (foco do
   offset 0) é **independente** de `Center` e o default é `(0,5,0,5)`: quando o
   SVG não tem `fx`/`fy` distintos de `cx`/`cy`, definir `GradientOrigin` igual a
   `Center` (senão o brilho desloca-se para o meio da caixa).
5. **Estilos Inkscape:** `style="..."` sobrepõe-se aos atributos de apresentação
   (ex.: `stroke-width`); ler o `style` antes de usar o atributo.

---

## 3. Cor

### 3.1 Tema escuro (predefinido)

| Token (`App.xaml`) | Valor | Uso |
| :--- | :--- | :--- |
| `AppBackgroundBrush` | `#05080A` | Fundo da janela e do canvas |
| `SidebarBrush` | `#121A1C` | Rail e barras laterais |
| `SurfaceBrush` | `#121A1E` | Cartões, células, campos, painéis |
| `SurfaceHoverBrush` | `#1C262A` | Hover em superfícies, toast, células "agora" |
| `TextBrush` | `#F1F5F3` | Texto primário e títulos |
| `SoftTextBrush` | `#C9D3CF` | Corpo secundário, valores de campo |
| `MutedTextBrush` | `#A7B3AE` | Metadados, ícones inativos, legendas |
| `DimTextBrush` | `#6D7A75` | Ícones desativados, notas de rodapé |
| `SubtleBorderBrush` | `#2AFFFFFF` | Borda padrão de cartões e separadores |
| `AccentBrush` | `#52DBC8` | Estado ativo, seleção, ação primária |
| `AccentHoverBrush` | `#6FF8E4` | Hover de acento (runtime: +22 % branco) |
| `AccentPressedBrush` | `#004F46` | Pressed de acento (runtime: −55 % luminosidade) |
| `AccentSoftBrush` | `#2152DBC8` (12,9 %) | Fundo de item ativo/hover em linhas planas |
| `SelectionBrush` | `#52DBC8` | Borda de seleção (configurável) |
| `SelectionThickness` | `3` | Espessura da seleção (1–6, configurável) |

### 3.2 Tema claro

| Token | Valor |
| :--- | :--- |
| `AppBackgroundBrush` | `#F4F7F6` |
| `SidebarBrush` | `#E7EEEE` → `#E7EEEB` |
| `SurfaceBrush` | `#FFFFFF` |
| `SurfaceHoverBrush` | `#ECF3F0` |
| `TextBrush` | `#121A1E` |
| `SoftTextBrush` | `#354541` |
| `MutedTextBrush` | `#5A6B66` |
| `DimTextBrush` | `#83918C` |
| `SubtleBorderBrush` | `#3310201C` |

### 3.3 Acentos disponíveis

| Chave (`accent`) | Valor |
| :--- | :--- |
| `teal` (predefinido) | `#52DBC8` |
| `blue` | `#5BA9FF` |
| `violet` | `#B48CF5` |
| `orange` | `#FFA05C` |

O runtime recalcula `AccentHover`, `AccentPressed` e `AccentSoft` a partir do acento
escolhido. **Nunca** codificar variantes de acento à mão.

### 3.4 Overlays e alphas normalizados

| Valor | Equivalente | Uso |
| :--- | :--- | :--- |
| `#0BFFFFFF` | 4,3 % branco | Fundo de cartão de definições |
| `#14FFFFFF` | 8 % | Borda de ferramenta/campo, divisores de painel do player |
| `#1FFFFFFF` | 12 % | Borda da folha, divisores de toolbar |
| `#2AFFFFFF` | 16,5 % | Borda padrão, hairline da barra de título |
| `#2EFFFFFF` | 18 % | Track de scrollbar |
| `#66FFFFFF` | 40 % | Borda de botão overlay |
| `#33242B33` | — | Fundo de botão overlay |
| `#1F52DBC8` | 12 % acento | Hover de cartão |
| `#2E52DBC8` | 18 % | Pressed de linha |
| `#4D52DBC8` | 30 % | Borda de botão ativo/fechar |
| `#7A52DBC8` | 48 % | Hover de borda de fechar |
| `#A8000000` | 66 % preto | Scrim da folha (44 % no tema claro) |

### 3.5 Regras de cor

- **Usa sempre `DynamicResource`** para brushes temáticos. O `UiThemeService`
  substitui as entradas do dicionário em runtime; `StaticResource` congela a cor e
  impede o tema de mudar (já causou um crash de arranque).
- Não inventar cinzentos: usa a rampa `Text → Soft → Muted → Dim`.
- Não usar branco/preto puros em superfícies. Só o player (sobre vídeo) usa
  `#FFFFFF`, `#000000` e alphas de vídeo.
- Estados de acento: **fundo suave** (`AccentSoftBrush`) para seleção/hover de
  linhas; **borda de acento** para foco; **acento sólido** apenas em ação primária,
  switch ligado e célula selecionada do guia.
- Erros usam `#C53030` sobre fundo escuro; não há token dedicado — manter o par
  contraste e não reutilizar o acento para erros.
- O gradiente de superfície flutuante é fixo: `#162024 → #10171B` (vertical).

---

## 4. Tipografia

Família: **Plus Jakarta Sans** (`/Resources/Fonts/#Plus Jakarta Sans,Segoe UI`),
fallback **Segoe UI**. `UiFontSize` = 13; `PopupFontSize` = 12. O utilizador pode
escolher `system`, `jakarta` ou `segoe` e um tamanho de 10–20 px.

| Papel | Tamanho | Peso | Altura | Uso |
| :--- | ---: | :--- | ---: | :--- |
| Display | 68 | Bold (700) | 1,2 | Título do hero da Home |
| Título de página | 26 | SemiBold (600) | auto | Guia, Definições, páginas |
| Título de folha | 22 | SemiBold | 29 | Cabeçalho de folha |
| Título de secção | 18 | SemiBold | auto | "Continuar a ver", detalhe |
| Título de cartão | 15 | ExtraBold (800) | auto | Cartão de definições |
| Título de linha | 14,5 | SemiBold | auto | Linha de definições |
| Corpo | 13 | Regular | 1,45 | Texto padrão (`UiFontSize`) |
| Corpo forte | 13 | SemiBold/Bold | auto | Botões, ênfase |
| Secundário | 12 | Regular | 1,4 | Subtítulos, horas, valores |
| Metadado | 11 | Regular/Medium | auto | Contagens, notas, legendas |
| Eyebrow | 11 | Bold | 15 | Etiqueta de acento acima do título |
| Micro | 9–10,5 | Medium/SemiBold | auto | **Só** badges e legendas sobre imagem |

Regras:

- **Texto de interface nunca abaixo de 11 px**; 9–10,5 px só sobre artwork ou em
  badges (rating, LIVE, categoria). Isto exclui títulos de página abaixo de 18 px.
- No máximo **dois pesos** por bloco visual; títulos em SemiBold, nunca Black.
- Títulos em *sentence case* ("Continuar a ver", "Fontes e guia"). `UPPERCASE` só
  em badges técnicos (`LIVE`, `AUTO`, `GO LIVE`).
- Uma linha: `TextTrimming=CharacterEllipsis`. Parágrafos: `TextWrapping=Wrap` com
  largura máxima; nunca `TextTrimming` em texto corrido.
- O hero usa 68 px e o synopsis 12 px com `LineHeight=19,26`. Fora do hero, não
  repetir 68 px.
- Em folhas, o corpo desce para 12–13 px (`PopupFontSize`), mas mantém a mesma
  rampa de cor.

---

## 5. Forma, espaçamento e elevação

### 5.1 Raios

| Raio | Uso |
| ---: | :--- |
| `24` | Folha de ações (`SettingsSheetBorder`) |
| `18` | Cartão de definições, botão pill (`BrandButton`, fechar) |
| `16` | Botão pill compacto (`GuideToolPillButton`) |
| `14` | Botão de ícone, dock do player, cabeçalho do player |
| `12` | Linha de ação da folha, painel do player |
| `10` | Nó de árvore |
| `8` | Ferramenta/campo do guia, célula EPG, campo de pesquisa do guia |
| `7` | Cartão de poster VOD |
| `6` | Chip compacto, badge de rating |
| `999` | Botões circulares do player, dots, avatar |

### 5.2 Espaçamento

Escala: **4, 6, 8, 10, 12, 14, 18, 24, 32**.

- Margem de página: **24** (laterais e topo; 18 no topo do cabeçalho).
- Gutter entre cartões: **5** (`SettingsCard.Margin`) ou **8–12** entre grupos.
- Padding interno de cartão: **14,12**.
- Padding de linha: **12,10**.
- Gutter de ícone em linha: **30** px (ícone 17 px).
- Separação título → linha de apoio: **2–3** px; linha → valor: **6–10** px.

### 5.3 Bordas e elevação

| Elemento | Borda | Sombra |
| :--- | :--- | :--- |
| Superfície/cartão | 1 px `SubtleBorderBrush` | nenhuma |
| Divisor interno | 1 px `SheetDividerBrush` (`#14FFFFFF`) | — |
| Ferramenta/campo | 1 px `#14FFFFFF` | — |
| Folha de ações | 1 px `#1FFFFFFF` | `0/18/28`, preto 55 % |
| Tooltip | 1 px `SubtleBorderBrush` | `0/4/12`, preto 45 % |
| Popup/context menu | 1 px `SubtleBorderBrush` | — |

Só existe **uma** sombra de elevação: a da folha. Não empilhar sombras.

---

## 6. Estrutura do shell

### 6.1 Barra de título

- 54 px de altura, `#E605080A` (quase opaca, deixa ver o hero), hairline inferior.
- Esquerda: estado (`StatusText`, 13 px, `MutedTextBrush`) em `28,15`.
- Direita: relógio (`HH:mm`, 16 px, Bold) e os botões de janela `48 × 45,9`
  (48,3 × 45,9), glifos de 24 px, espaçamento ≈ 2 px.
- A barra é arrastável (`MouseLeftButtonDown`); sem chrome nativo
  (`WindowStyle=None`, `ResizeMode=NoResize`).

### 6.2 Rail de navegação

- Contentor `70 × 583`, `rx 25,93`, `#F0121A1E`, borda `#12FFFFFF` 0,74.
- Botões `48 × 49,3`, `rx 14`, sem fundo; ícone 24 px, `MutedTextBrush`.
- **Ativo** (`NavButtonActive`): fundo `AccentSoftBrush`, ícone `AccentBrush`.
- **Hover**: `SurfaceHoverBrush`, ícone `TextBrush` (herdado de `GeometryButton`).
- **Foco**: borda `AccentBrush` 1 px.
- **Indisponível** (`NavButtonSoon`): `IsEnabled=False`, opacidade 0,4, tooltip
  visível mesmo desativado.
- Ordem canónica: Pesquisar, Início, Live TV, Desporto, Guia, Filmes, Séries,
  Downloads, Mais. O avatar fica no fundo do rail.

### 6.3 Região de conteúdo

- `96,54 1824 × 1026` (5 %–95 %). Cada página recebe esta área e aplica 24 px de
  margem interna.
- Cabeçalho de página: `Margin="24,18,24,10"`; título 26 SemiBold; *hint* 12
  `MutedTextBrush` com 3 px de intervalo; breadcrumb 11,5 à direita.
- Rodapé de estado (quando existe): borda superior 1 px `SubtleBorderBrush`,
  `Padding="24,10"`, texto `Muted/Dim`.
- Páginas com scroll: `ScrollViewer` transparente, padding `12,4,12,20`, sem
  scrollbar nativa (ver 7.12).

### 6.4 Home

- Hero `1920 × 595,1` a partir de `y=54`, com gradiente horizontal
  `#0A1418 → #070C10 (48 %) → #05080A` e gradiente vertical para o fundo.
- Conteúdo do hero: eyebrow 15 Bold acento com *dot* de 10,8; título 68 Bold;
  metadata 14 `SoftTextBrush`; synopsis 12/19,26 com 691 px de largura.
- Ações: `Play` 180 × 53,9 (`BrandButton`, `rx 18`), `Trailer` 160 × 53,9
  (`OverlayButton`), ações de ícone 59,4 × 53,9 (`rx 14`, fundo overlay).
- Dots de paginação: inativo `31,1 × 5,4`, ativo `63,5 × 5,4`, `rx 2`; passo 67 px.
- "Continuar a ver": título 18 SemiBold em `120,629`; cartões `230 × 127`
  (`rx 8`), imagem uniforme, gradiente inferior, categoria 9, linha de progresso
  115 × 4, título 11,5 SemiBold e "visto há" 10 Muted.
- Scroll horizontal: 5,4 px, track branco 18 %, thumb de acento, sem setas.

---

## 7. Componentes

### 7.1 Botões

| Estilo | Geometria | Fundo / borda | Texto / ícone | Estados |
| :--- | :--- | :--- | :--- | :--- |
| `BrandButton` | pill `rx 18`, padding `14,6`, altura 32–36 | `AccentBrush`, sem borda | Branco, 13 SemiBold | Hover `AccentHover`; Pressed `AccentPressed`; Disabled 0,5 |
| `OverlayButton` | pill `rx 18`, padding `14,7` | `#33242B33`, borda `#66FFFFFF` | Branco, 13 SemiBold | Hover `#4A26A69A` + borda 67 %; Pressed acento |
| `GeometryButton` | `rx 14`, padding 8 | transparente | glifo *stroke* 1,8 `Muted` | Hover `SurfaceHover` + `Text`; Foco borda acento; Disabled 0,4 |
| `FilledGeometryButton` | `rx 14` | transparente | glifo preenchido | Igual, hover `AccentHover` |
| `CircleGeometryButton` | `rx 999` | transparente | branco | Hover fundo acento + glifo `#04140F` |
| `GuideToolButton` | `h 32`, `min-w 70`, `rx 8` | `SurfaceBrush`, borda `#14FFFFFF` | 12, `Muted` | Hover borda acento; Foco acento; Pressed soft; Disabled 0,5 |
| `GuideToolButtonActive` | idem | `AccentSoftBrush`, borda `#4D52DBC8` | `Accent`, SemiBold | — |
| `GuideToolPillButton` | `h 32`, `rx 16` | ativo | `Accent` | Hover borda acento; Pressed `AccentPressed` |
| `SheetCloseButton` | `150 × 36`, `rx 18` | `AccentSoftBrush`, borda `#4D52DBC8` | `Accent`, 13 SemiBold | Hover `#2E52DBC8`/`#7A52DBC8`; Pressed `AccentPressed` |
| `SheetIconCloseButton` | `36 × 36`, `rx 18` | idem | glifo 14 | idem |
| `SheetLinkButton` | texto | transparente | 11, `Dim` | Hover `Muted` |

Regras: uma só ação primária por ecrã; ações destrutivas usam texto de erro, não
acento; botões só de ícone têm 32–44 px e `AutomationProperties.Name`.

### 7.2 Cabeçalhos e barras de ferramentas

- Título 26 + *hint* 12; nada de subtítulos em maiúsculas.
- Barra de ferramentas do Guia: altura 32, `rx 8`, fundo `SurfaceBrush`, borda
  `#14FFFFFF`; separadores de 10 px entre grupos e 4 px dentro do grupo.
- Campos da barra: 140 px (data), 180 px (categoria/pesquisa), 70 px (`Agora`),
  86 px (dias), 90 px (atualizar). Ícone de 14 px num gutter de 30 px.
- `Atualizar` fica alinhado à direita e usa o glifo `Refresh` + rótulo curto.
- A barra pode fazer wrap em duas linhas; nunca comprime campos abaixo de 140 px.

### 7.3 Cartões

| Cartão | Geometria | Conteúdo | Estados |
| :--- | :--- | :--- | :--- |
| Definições | `250 × ≥112`, `rx 18`, padding `14,12`, margem 5 | ícone 20 + contagem 12 Bold; título 15 ExtraBold; resumo 11,5 Medium | Hover `#1F52DBC8` + borda acento |
| Poster VOD | 152 de largura, capa 228, `rx 7`, fundo `#0D1417` | capa, rating 9, favorito, progresso 3; título 11 SemiBold, meta 9 | Hover herdado do cartão; contexto por clique direito |
| Home "continuar" | 230 × 127, `rx 8` | imagem, gradiente, categoria 9, progresso 4, título 11,5, tempo 10 | Seleção por `SelectionBrush` |
| Desporto (linha) | 268,8 × auto, padding `8,4`, `rx 6` | título 11 SemiBold; estado 10 acento | Hover `SurfaceHover` |

- Cartões não têm sombra; a hierarquia vem do fundo `#0BFFFFFF`/`SurfaceBrush` e da
  borda de 1 px.
- Imagens usam `Stretch=Uniform` em logótipos e `UniformToFill` em posters, sempre
  com `BitmapScalingMode=HighQuality` e `ClipToBounds`.

### 7.4 Linhas e listas

- Linha de definições: `Padding="12,10"`, borda inferior 1 px `#2AFFFFFF`, hover
  `#0BFFFFFF`; gutter de ícone 30 px, ícone 17 px *stroke*; título 14,5 SemiBold;
  linha 11,5 Muted; valor 12,5 SemiBold acento; *chevron* 10 px com 6 px de margem.
- Linhas sem ação ficam a 0,62 de opacidade e sem cursor de mão; nunca usar
  `Opacity` em linhas ativas.
- Linha do guia: 54 px (× densidade), logótipo 42 × 30 num gutter de 46; nome 12;
  contagem de variantes 11 acento. Célula: altura `linha − 4`, `rx 8`, padding
  `8,4`, título 12 SemiBold, hora 11 Muted.
- Célula "agora": `SurfaceHoverBrush`; "correspondência": soft + borda acento 2 px;
  "selecionada": acento sólido; "passada": opacidade 0,5; lacuna: fundo + borda
  subtil.

### 7.5 Chips, segmentos e tags

- Chip: `rx 12`, padding `10,5`, margem esquerda 3, fundo `#0BFFFFFF`, borda
  `SubtleBorderBrush`; texto 11,5.
- Segmento ativo: fundo `AccentSoftBrush` + texto `AccentBrush`; inativo:
  `SurfaceBrush` + `MutedTextBrush`.
- Tag: `AccentSoftBrush` + borda acento + texto 10,5 Bold acento.
- Nunca usar chips como botões primários; são filtros/estado.

### 7.6 Campos de entrada

- Altura padrão 32 (36 em formulários maiores), `rx 8`, fundo `SurfaceBrush`,
  borda `#14FFFFFF`, texto `SoftTextBrush`, 12, `CaretBrush=Accent`.
- Campo de pesquisa: ícone 14–16 px num gutter de 30; `Padding` interno 8–10.
- `SoftInput` (WPF TextBox): borda 1, padding `10,6`, altura 32–36.
- Pesquisa de Definições: `rx 18`, padding `14,8`, texto 14; contagem 11,5 à direita.
- Foco: borda acento 1 px; erro: borda/texto `#C53030`, mensagem 11,5 por baixo.
- Placeholders em `DimTextBrush`; nunca como `Text` pré-preenchido.

### 7.7 Interruptor (`SettingsToggle`)

- Área de toque `64 × 40`; track `52 × 28`, `rx 14`; thumb 22 px com margem 3.
- Desligado: track `SurfaceHoverBrush` + borda `SubtleBorderBrush`; thumb
  `SoftTextBrush`.
- Ligado: track `AccentBrush` (borda igual); thumb `#0B1416` alinhado à direita,
  com anel de 1 px `AccentHoverBrush` a 35 %.
- Foco: anel `64 × 40`, `rx 20`, fundo `#1A52DBC8`, borda `#5952DBC8`.
- Desativado: opacidade 0,45.
- O `Content` ("Ativado"/"Desativado") existe para automação e lógica; **não** é
  desenhado.

### 7.8 Folhas de ações (modais)

Padrão canónico (detalhe completo em `docs/design/action-sheet-style.md`):

- Folha `480 × 520`, centrada, `rx 24`, padding 24, gradiente `#162024 → #10171B`,
  borda `#1FFFFFFF`, sombra `0/18/28` a 55 %.
- Scrim `#A8000000` (66 %) sobre o conteúdo, sem cobrir o rail.
- Cabeçalho ≈ 68 px: eyebrow 11 Bold acento; título 22 SemiBold; subtítulo 12
  Muted (uma linha, ellipsis).
- Divisor 1 px `#14FFFFFF` com 10 px de margem; lista de linhas `36 + 4` (gutter do
  divisor); rodapé com divisor a 6 px e botão Fechar `150 × 36`, `rx 18`.
- Linha de ação: `SheetActionButton`, `rx 12`, padding `18,0,12,0`, transparente;
  hover soft; pressed `#2E52DBC8`; foco borda `SelectionBrush` 1–3 px. Ícone 16 px
  *stroke* 1,8, texto 13, valor 12 à direita.
- Estado ativo: fundo `AccentSoftBrush` + ícone/seta em acento; inativo:
  transparente + texto Muted + ícone Dim. **Nunca** aplicar 0,55 ao botão inteiro.
- Variante sem rodapé: X de 36 × 36 no canto superior direito; `Esc` fecha.
- Variante árvore: linhas de 33 px, `rx 10`, passo de 20 px por nível, guia vertical
  de 1 px (`SheetDividerBrush`).

### 7.9 Tooltip, menu e contexto

- Tooltip: gradiente `#162024 → #10171B`, borda `SubtleBorderBrush`, `rx 8`,
  padding `10,6`, texto 12, sombra `0/4/12` a 45 %.
- Context menu: fundo `SurfaceBrush`, borda 1 px, itens 13 com padding `10,6`;
  highlight `SurfaceHoverBrush` + texto acento; desativado 0,45.
- Separadores: 1 px `SubtleBorderBrush`, margem `6,4`.

### 7.10 Scrollbars

- Espessura **5,4 px**, `rx 2,7`, sem setas.
- Track `#2EFFFFFF` (18 %); thumb `AccentBrush`; hover `AccentHoverBrush`; arrasto
  `AccentPressedBrush`.
- Visível apenas quando há conteúdo (`ComputedVerticalScrollBarVisibility`).
- Horizontal: track de largura total, thumb com largura fixa (63,5 px na Home).
- Roda do rato: um *notch* = um cartão/linha; animação de 16 ms com fator 0,28
  (ease-out) até ao alvo; `Shift` desloca horizontalmente (120 px por notch).

### 7.11 Toast de progresso

- `460,8 × 59,4`, `rx 20`, fundo `SurfaceHoverBrush`, borda `AccentBrush` 1 px,
  padding `14,8`.
- Spinner 18 px acento + 12 px de intervalo; título 13 SemiBold; detalhe 11 Muted.
- Não bloqueia interação (`IsHitTestVisible=False`); desaparece quando o progresso
  termina.

### 7.12 Estado vazio

- Centrado no contentor, título 20 SemiBold e *hint* 14 Muted com 8 px de intervalo.
- Sem ilustração; nunca usar caixas ou bordas adicionais.

### 7.13 HUD do player

- Sobre vídeo, sempre com scrims: topo 22 % da altura (`#99000000 → transparente`),
  fundo 20 % (`transparente → #B3000000`).
- Cabeçalho: `1900 × 150` (a 1920 × 1080), `rx 14`, `#CC05080A`, borda
  `#14FFFFFF`, margem 10/5, padding 10/8. Voltar 32 px + logótipo 54 × 54 (`rx 7`)
  + nome 13 SemiBold + blocos Agora/A Seguir 11/13 e progresso de 2 px.
- Botões de ícone: 32 × 32 circulares, glifo 24, fundo transparente; hover acento
  sólido com glifo `#04140F`.
- Transporte central: `244 × 100`, `rx 30`, `#B80A0A0A`, borda `#24FFFFFF`;
  três glifos de 24 px com 38 px entre si.
- Dock inferior: altura `0,10 × H`, `rx 14`, `#99000000`, borda `#14FFFFFF`,
  padding `10,8`; seek de 3 px com thumb de 10 px; botões 32 px.
- Painéis (legendas, áudio, fontes): `#EE05080A`, `rx 12`, borda `#1AFFFFFF`,
  padding 12, título 13 SemiBold, corpo 12.
- Auto-hide após **4 s**; reaparece com movimento do rato, clique ou teclado.

---

## 8. Iconografia

- Catálogo único: `OwnTVIcons` (paths de 24 × 24, herdados de `StageGlyph`).
- Traço **1,8**, pontas e junções redondas, sem preenchimento; glifos sólidos
  (play, favorito, rec, live) usam preenchimento e ficam em `FilledGeometryButton`.
- Tamanhos de render: **24** (rail, HUD), **20** (cartão de definições), **17**
  (linha), **16** (ação de folha), **14** (toolbar, botões de fechar), **10–13**
  (indicadores).
- Cores: `MutedTextBrush` em repouso; `TextBrush` em hover; `AccentBrush` em estado
  ativo/seleção; `DimTextBrush` em indisponível.
- **Nunca** desenhar ícones diretamente na view: acrescentar ao catálogo. Um glifo
  novo deve ser legível a 14 px e partilhar a grelha de 24.
- Não usar fontes de ícones nem imagens raster para glifos.

---

## 9. Estados e interação

| Estado | Superfície plana (nav, folha) | Superfície material (cartão, campo) | Texto/ícone |
| :--- | :--- | :--- | :--- |
| Normal | transparente | `SurfaceBrush` | `Text`/`Soft`/`Muted` |
| Hover | `AccentSoftBrush` | `SurfaceHoverBrush` (cartão: soft + borda acento) | inalterado/`Text` |
| Pressed | `#2E52DBC8` | `SurfaceHoverBrush` escurecido | inalterado |
| Foco de teclado | borda `SelectionBrush` 1–3 px | borda acento 1 px | inalterado |
| Selecionado | `AccentSoftBrush` + texto acento | borda `SelectionBrush` 3 px | `AccentBrush` |
| Desativado | transparente | opacidade 0,4–0,5 **ou** texto Dim | `DimTextBrush` |
| Carregando | spinner 18 px acento | — | `MutedTextBrush` |

Regras:

- **Foco sempre visível**; nunca `FocusVisualStyle=null` sem anel próprio.
- `SelectionBrush` e `SelectionThickness` são configuráveis (1–6); não assumir
  acento nem 3 px.
- Um clique numa linha plana = ação; duplo clique só em grelhas/cartões de conteúdo.
- `Esc` fecha folhas/painéis e sai do player; `Space` alterna reprodução; `M` mute.
- Teclas de navegação: `Ctrl+1..4`, `Ctrl+F`, `F5`.
- Feedback imediato: hover/pressed sem animação; scroll com easing; nada acima de
  ~160 ms exceto o auto-hide do player.

---

## 10. Conteúdo e localização

- Idioma canónico: **PT-PT**; espelho **EN-US**. Todas as cadeias em
  `Resources/Strings*.resx` (26 línguas Core); zero literais nas views.
- Títulos em *sentence case*; verbos no infinitivo ou imperativo curto
  ("Abrir agora", "Tentar novamente").
- Usar aspas e reticências tipográficas (`…`), não três pontos.
- Números, datas e horas pela cultura atual; horas do guia em `HH:mm`.
- Nomes de canais: usar `ChannelDisplayName` na apresentação (remove sufixos
  HD/FHD/4K/SD/HEVC/H264/AV1/720p/1080p/PT/BR/EN/VIP); pesquisa e tooltip mantêm o
  nome bruto.
- Mensagens de erro: o que falhou + o que fazer, sem código técnico nem ponto final.

---

## 11. Acessibilidade

- Contraste mínimo 4,5:1 para corpo. `Muted` e `Dim` só para texto auxiliar; nunca
  para informação essencial.
- Alvos de toque: ≥ 32 px em barras densas, ≥ 44 px em páginas; os botões do HUD
  podem ser 32 px por serem sobreposição de vídeo.
- Todo o botão só de ícone tem `ToolTip` **e** `AutomationProperties.Name`.
- Ordem de tabulação lógica; foco inicial no primeiro controlo útil da folha.
- Não usar cor como único indicador: seleção tem também borda/preenchimento; erros
  têm texto.
- A escala 80–150 % não pode cortar texto: evitar alturas fixas em blocos de texto;
  usar `Auto`/`*` e `TextTrimming` só em linhas únicas.

---

## 12. Regras de ouro e anti-padrões

**Fazer**

- Reutilizar estilos de `App.xaml` em vez de recriar templates.
- Usar `DynamicResource` para tudo o que é temático.
- Manter uma ação primária por ecrã e o acento reservado a estado.
- Alinhar à grelha de 4 px e às margens de 24 px.
- Adicionar glifos ao catálogo e cadeias ao `.resx`.

**Evitar**

- Gradientes decorativos, vidro, brilhos e sombras múltiplas.
- Texto abaixo de 11 px em conteúdo (exceto badges sobre imagem).
- Títulos de página pequenos para "caber": resolver com layout, não com 9 px.
- `StaticResource` em brushes que o tema substitui.
- `Opacity` global em linhas/botões desativados quando há cores próprias.
- Cores hex de superfície fora dos tokens (exceto overlays de vídeo e artwork).
- Novos raios, novos tamanhos de ícone ou novos pesos fora desta tabela.
- Toolbars com mais de duas linhas ou campos abaixo de 140 px.

---

## 13. Checklist para um novo ecrã

1. A página vive na região `96,54 1824 × 1026` com margem 24? (Só a Home é full-bleed.)
2. Cabeçalho com título 26 SemiBold + hint 12 Muted + breadcrumb 11,5?
3. Usa os estilos existentes (`SettingsCard`, `SettingsRow`, `GuideToolButton`,
   `BrandButton`, `Sheet*`, `SettingsToggle`) antes de criar novos?
4. Todos os brushes temáticos são `DynamicResource`?
5. Tipografia dentro da escala e no máximo 3 níveis por bloco?
6. Ações primárias em acento; destrutivas em erro; uma primária por ecrã?
7. Estados de hover, foco, pressed, selecionado e desativado definidos?
8. Ícones do catálogo, com nome de automação e tooltip?
9. Textos no `.resx` (PT-PT + EN-US) e layout resiste a +30 % de texto?
10. Scrollbars a 5,4 px e roda com um notch = um item?
11. Alvos ≥ 32 px (44 em conteúdo) e foco sempre visível?
12. Atualizado o mockup SVG 1920 × 1080 e, se mudou um token, este documento?

---

## 14. Mapa de recursos (`App.xaml`)

| Recurso | Tipo | Onde usar |
| :--- | :--- | :--- |
| `AppBackgroundBrush`, `SidebarBrush`, `SurfaceBrush`, `SurfaceHoverBrush` | Brush | Fundos |
| `TextBrush`, `SoftTextBrush`, `MutedTextBrush`, `DimTextBrush` | Brush | Texto e ícones |
| `AccentBrush`, `AccentHoverBrush`, `AccentPressedBrush`, `AccentSoftBrush` | Brush | Acento e estados |
| `SelectionBrush`, `SelectionThickness` | Brush/Thickness | Foco e seleção |
| `SubtleBorderBrush`, `SheetDividerBrush`, `SheetScrimBrush` | Brush | Bordas, divisores, véu |
| `UiFontFamily`, `UiFontSize`, `PopupFontFamily`, `PopupFontSize` | Fonte | Tipografia |
| `SettingsSheetEffect`, `ToolTipShadow` | Effect | Elevação |
| `SettingsCard`, `SettingsCardTitle`, `SettingsCardSummary`, `SettingsCardCount` | Estilo | Cartões |
| `SettingsRow`, `SettingsRowTitle`, `SettingsRowLine`, `SettingsRowValue` | Estilo | Linhas |
| `SettingsToggle` | Estilo | Interruptor |
| `SettingsChip`, `SettingsSearchBorder`, `SettingsSearchBox` | Estilo | Chips/pesquisa |
| `SettingsSectionHead`, `SettingsNote`, `SettingsBreadcrumb` | Estilo | Secções/notas |
| `BrandButton`, `OverlayButton` | Estilo | Ações |
| `GeometryButton`, `FilledGeometryButton`, `CircleGeometryButton`, `FilledCircleGeometryButton` | Estilo | Ícones |
| `SettingsSheetBorder`, `SheetEyebrowText`, `SheetTitleText`, `SheetSubtitleText` | Estilo | Folha |
| `SheetActionButton`, `SheetActionIcon`, `SheetActionText`, `SheetActionValue` | Estilo | Linhas da folha |
| `SheetCloseButton`, `SheetIconCloseButton`, `SheetLinkButton`, `SheetTreeButton` | Estilo | Fecho/árvore |
| `SheetScrollBar`, `SheetScrollBarThumb`, `SheetScrollViewer` | Estilo | Scroll da folha |
| `GuideToolButton`, `GuideToolButtonActive`, `GuideToolPillButton` | Estilo | Toolbar EPG |
| `GuideScrollBarHorizontal`, `GuideScrollBarVertical` | Estilo | Scroll do guia |
| `SoftInput`, `SoftCombo` | Estilo | Formulários |

---

## 15. Convenções para mockups SVG

- `viewBox="0 0 1920 1080"` (desktop) com `1 unidade = 1 px`; nada de `transform`
  global que esconda coordenadas.
- Grupos com `id` em **kebab-case** e nome visual inequívoco:
  `barra-titulo`, `rail-navegacao`, `cabecalho-pagina`, `barra-ferramentas`,
  `cartao-destaque`, `folha-acoes`, `painel-lateral`, `barra-estado`.
- SVG autocontido: sem fontes externas, folhas de estilo ou imagens remotas; texto
  como `<text>` editável; ícones como `<path>`.
- Ordem de desenho: fundo → superfícies → conteúdo → sobreposições → estados.
- Cada estado interativo é um grupo próprio (`estado-hover`, `estado-foco`,
  `estado-desativado`) para poder ser ligado/desligado na revisão.
- O ficheiro de referência global é `mockups/style-guide-board.svg`; os ecrãs novos
  devem ser mockups separados que reutilizem estes estilos.

---

## 16. Referências

- `src/OwnTV.Desktop.App/App.xaml` — tokens e estilos.
- `src/OwnTV.Desktop.App/Theming/UiThemeService.cs` — tema, acentos, fontes, escala.
- `src/OwnTV.Desktop.App/Views/LayoutMetrics.cs` — conversores proporcionais.
- `docs/design/action-sheet-style.md` — folha de ações e variante árvore.
- `mockups/style-guide-board.svg` — prancha visual deste documento.
- `mockups/home-window-1920.svg`, `mockups/epg-guide-page.svg`,
  `mockups/settings-playlist-source-menu.svg` — referências de superfície.
