// Display a custom 8x8 cat tile from chr_customtile.s.
pal_col(0, DarkBlue);
pal_col(1, Magenta);
pal_col(2, Yellow);
pal_col(3, White);

vram_adr(NTADR_A(15, 14));
vram_put(0x01);

ppu_on_all();

while (true) ;
