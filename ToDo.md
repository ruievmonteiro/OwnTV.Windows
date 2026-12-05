## Nota honesta

`PlaylistPillText` usa o nome real do provider. Rating só aparece quando `Rating>0`.

## hero-versoes-proposta

`HeroVersions` está implementado visualmente: botão `hero-versoes-proposta` (`Button`, **sem número**, ícone `OwnTVIcons.Layers` centrado, fundo `#1AFFFFFF`/`ffffff1a`, `BorderBrush=#66FFFFFF`, `BorderThickness=0.74`, `CornerRadius=10.37`, `71.2x53.92`, `x=490`,`y=525`, não oculto, sem `IsPressed` accent/`FocusVisualStyle`). **A funcionalidade do botão ainda não está implementada.**

- **Necessidade:** implementar a funcionalidade do botão `HeroVersions` (`hero-versoes-proposta`): comportamento ao clicar (`Click`) e ligação a uma fonte real de versões.
- **Motivo:** não há `VersionCount`/`Versions` em `HomeHero`/`HomeVodTile`/`VodTitle`; inventar "5" ou contar seria fabricar dados. Por isso o número não é mostrado e `Click` não está ligado.

## Keep watching - cartao rect16 (movie/series)

No caso de **movie ou series**, o `rect16` mostra **só a imagem do poster**. O poster do TMDB é obtido quando `metadata_source=tmdb` e o cartão ainda não tem arte: `HomeLibraryService` chama `ITmdbVodClient.FindAsync`, popular `HomeVodTile.ImageUrl` com `TitleArtUrl` (poster `poster_path`) e guarda os metadados em cache. Sem poster (ou com `metadata_source=provider/off`), o `rect16` mantém o gradiente `grad-still`.
