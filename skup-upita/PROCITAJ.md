# Skup upita za proveru

Iz foldera projekta (grana `v1-integracija`):

    dotnet run --project GrainCompiler.Bench -- skup-upita/osnovni.json skup-upita/baze
    dotnet run --project GrainCompiler.Bench -- skup-upita/with-i-podupiti.json skup-upita/baze
    dotnet run --project GrainCompiler.Bench -- skup-upita/tezi.json skup-upita/baze --dbs 60
    dotnet run --project GrainCompiler.Bench -- skup-upita/ostali-agregati.json skup-upita/baze

Polje `expected` u prva tri skupa je `fanout` ako je na nekoj nasumičnoj bazi red mere ušao u istu grupu više puta.
U `tezi.json` su dve oznake ispravljene ručno, jer nasumične baze nisu sadržale primer koji se vidi tek na ručno napravljenim podacima.

U `ostali-agregati.json` oznaka je `fanout` ako se rezultat na nekoj bazi razlikuje od rezultata u kom je svaki red uračunat jednom.
