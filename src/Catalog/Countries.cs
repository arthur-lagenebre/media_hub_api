namespace MediaHub.Catalog;

/// <summary>Le nom français d'un pays que MusicBrainz donne en anglais ; une ville ou une région garde le nom reçu.</summary>
public static class Countries
{
    private static readonly Dictionary<string, string> Names = new()
    {
        ["Albania"] = "Albanie", ["Algeria"] = "Algérie", ["Andorra"] = "Andorre", ["Antigua and Barbuda"] = "Antigua-et-Barbuda", ["Argentina"] = "Argentine",
        ["Armenia"] = "Arménie", ["Australia"] = "Australie", ["Austria"] = "Autriche", ["Azerbaijan"] = "Azerbaïdjan", ["Bahrain"] = "Bahreïn",
        ["Barbados"] = "Barbade", ["Belarus"] = "Biélorussie", ["Belgium"] = "Belgique", ["Benin"] = "Bénin", ["Bhutan"] = "Bhoutan",
        ["Bolivia"] = "Bolivie", ["Bosnia and Herzegovina"] = "Bosnie-Herzégovine", ["Brazil"] = "Brésil", ["Bulgaria"] = "Bulgarie", ["Cambodia"] = "Cambodge",
        ["Cameroon"] = "Cameroun", ["Cape Verde"] = "Cap-Vert", ["Central African Republic"] = "République centrafricaine", ["Chad"] = "Tchad", ["Chile"] = "Chili",
        ["China"] = "Chine", ["Colombia"] = "Colombie", ["Comoros"] = "Comores", ["Croatia"] = "Croatie", ["Cyprus"] = "Chypre",
        ["Czech Republic"] = "Tchéquie", ["Czechia"] = "Tchéquie", ["Czechoslovakia"] = "Tchécoslovaquie", ["Democratic Republic of the Congo"] = "République démocratique du Congo", ["Denmark"] = "Danemark",
        ["Dominica"] = "Dominique", ["Dominican Republic"] = "République dominicaine", ["East Germany"] = "Allemagne de l'Est", ["Ecuador"] = "Équateur", ["Egypt"] = "Égypte",
        ["El Salvador"] = "Salvador", ["Equatorial Guinea"] = "Guinée équatoriale", ["Eritrea"] = "Érythrée", ["Estonia"] = "Estonie", ["Ethiopia"] = "Éthiopie",
        ["Fiji"] = "Fidji", ["Finland"] = "Finlande", ["Gambia"] = "Gambie", ["Georgia"] = "Géorgie", ["Germany"] = "Allemagne",
        ["Greece"] = "Grèce", ["Grenada"] = "Grenade", ["Guinea"] = "Guinée", ["Guinea-Bissau"] = "Guinée-Bissau", ["Haiti"] = "Haïti",
        ["Hungary"] = "Hongrie", ["Iceland"] = "Islande", ["India"] = "Inde", ["Indonesia"] = "Indonésie", ["Iraq"] = "Irak",
        ["Ireland"] = "Irlande", ["Israel"] = "Israël", ["Italy"] = "Italie", ["Ivory Coast"] = "Côte d'Ivoire", ["Jamaica"] = "Jamaïque",
        ["Japan"] = "Japon", ["Jordan"] = "Jordanie", ["Kuwait"] = "Koweït", ["Kyrgyzstan"] = "Kirghizistan", ["Latvia"] = "Lettonie",
        ["Lebanon"] = "Liban", ["Liberia"] = "Libéria", ["Libya"] = "Libye", ["Lithuania"] = "Lituanie", ["Malaysia"] = "Malaisie",
        ["Malta"] = "Malte", ["Marshall Islands"] = "Îles Marshall", ["Mauritania"] = "Mauritanie", ["Mauritius"] = "Maurice", ["Mexico"] = "Mexique",
        ["Micronesia"] = "Micronésie", ["Moldova"] = "Moldavie", ["Mongolia"] = "Mongolie", ["Montenegro"] = "Monténégro", ["Morocco"] = "Maroc",
        ["Myanmar"] = "Birmanie", ["Namibia"] = "Namibie", ["Nepal"] = "Népal", ["Netherlands"] = "Pays-Bas", ["New Zealand"] = "Nouvelle-Zélande",
        ["Nigeria"] = "Nigéria", ["North Korea"] = "Corée du Nord", ["North Macedonia"] = "Macédoine du Nord", ["Norway"] = "Norvège", ["Palau"] = "Palaos",
        ["Papua New Guinea"] = "Papouasie-Nouvelle-Guinée", ["Peru"] = "Pérou", ["Poland"] = "Pologne", ["Puerto Rico"] = "Porto Rico", ["Republic of the Congo"] = "République du Congo",
        ["Romania"] = "Roumanie", ["Russia"] = "Russie", ["Saint Kitts and Nevis"] = "Saint-Christophe-et-Niévès", ["Saint Lucia"] = "Sainte-Lucie", ["Saint Vincent and the Grenadines"] = "Saint-Vincent-et-les-Grenadines",
        ["San Marino"] = "Saint-Marin", ["Sao Tome and Principe"] = "Sao Tomé-et-Principe", ["Saudi Arabia"] = "Arabie saoudite", ["Senegal"] = "Sénégal", ["Serbia"] = "Serbie",
        ["Serbia and Montenegro"] = "Serbie-et-Monténégro", ["Singapore"] = "Singapour", ["Slovakia"] = "Slovaquie", ["Slovenia"] = "Slovénie", ["Solomon Islands"] = "Îles Salomon",
        ["Somalia"] = "Somalie", ["South Africa"] = "Afrique du Sud", ["South Korea"] = "Corée du Sud", ["South Sudan"] = "Soudan du Sud", ["Soviet Union"] = "Union soviétique",
        ["Spain"] = "Espagne", ["Sudan"] = "Soudan", ["Sweden"] = "Suède", ["Switzerland"] = "Suisse", ["Syria"] = "Syrie",
        ["Taiwan"] = "Taïwan", ["Tajikistan"] = "Tadjikistan", ["Tanzania"] = "Tanzanie", ["Thailand"] = "Thaïlande", ["Timor-Leste"] = "Timor oriental",
        ["Trinidad and Tobago"] = "Trinité-et-Tobago", ["Tunisia"] = "Tunisie", ["Turkey"] = "Turquie", ["Türkiye"] = "Turquie", ["Turkmenistan"] = "Turkménistan",
        ["Uganda"] = "Ouganda", ["United Arab Emirates"] = "Émirats arabes unis", ["United Kingdom"] = "Royaume-Uni", ["United States"] = "États-Unis", ["Uzbekistan"] = "Ouzbékistan",
        ["Vatican City"] = "Vatican", ["Vietnam"] = "Viêt Nam", ["Yemen"] = "Yémen", ["Yugoslavia"] = "Yougoslavie", ["Zambia"] = "Zambie",
        ["England"] = "Angleterre", ["Scotland"] = "Écosse", ["Wales"] = "pays de Galles", ["Northern Ireland"] = "Irlande du Nord", ["[Worldwide]"] = "Monde entier",
        ["[Unknown]"] = ""
    };

    public static string French(string area) => Names.GetValueOrDefault(area, area);
}
