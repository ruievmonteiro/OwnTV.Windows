## Nota honesta

`PlaylistPillText` usa o nome real do provider. Rating só aparece quando `Rating>0`.

## hero-versoes-proposta

`HeroVersions` está implementado visualmente: botão `hero-versoes-proposta` (`Button`, **sem número**, ícone `OwnTVIcons.Layers` centrado, fundo `#1AFFFFFF`/`ffffff1a`, `BorderBrush=#66FFFFFF`, `BorderThickness=0.74`, `CornerRadius=10.37`, `71.2x53.92`, `x=490`,`y=525`, não oculto, sem `IsPressed` accent/`FocusVisualStyle`). **A funcionalidade do botão ainda não está implementada.**

- **Necessidade:** implementar a funcionalidade do botão `HeroVersions` (`hero-versoes-proposta`): comportamento ao clicar (`Click`) e ligação a uma fonte real de versões.
- **Motivo:** não há `VersionCount`/`Versions` em `HomeHero`/`HomeVodTile`/`VodTitle`; inventar "5" ou contar seria fabricar dados. Por isso o número não é mostrado e `Click` não está ligado.
