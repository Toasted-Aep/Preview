using PreviewClone.Core.Abstractions.Forms;

namespace PreviewClone.Core.Forms;

/// <summary>
/// The documented multilingual AutoFill keyword table (M3-DESIGN §1): for each <see cref="PersonalInfoKeys"/> key, the
/// label phrases that identify it in English (en), German (de), French (fr), Spanish (es), Italian (it), Dutch (nl),
/// Portuguese (pt) and Turkish (tr), plus common AcroForm field-name spellings. Phrases are compared after
/// <see cref="AutoFillMatcher.Tokenize"/> (lower case, diacritics folded, camelCase/punctuation split), so
/// "Straße", "strasse" and "STRASSE" are the same phrase.
/// </summary>
public static class AutoFillKeywords
{
    /// <summary>Gets the table: key → language code → phrases. Language "xx" holds language-neutral field-name spellings.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyList<string>>> Table { get; } =
        new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyList<string>>>
        {
            [PersonalInfoKeys.GivenName] = Langs(
                en: ["first name", "given name", "forename", "first"],
                de: ["vorname", "rufname"],
                fr: ["prénom", "prenom"],
                es: ["nombre", "nombre de pila"],
                it: ["nome", "nome di battesimo"],
                nl: ["voornaam", "roepnaam"],
                pt: ["primeiro nome", "nome próprio"],
                tr: ["ad", "adı", "adınız", "isim"],
                xx: ["fname", "firstname", "givenname"]),
            [PersonalInfoKeys.MiddleName] = Langs(
                en: ["middle name", "middle initial", "middle"],
                de: ["zweiter vorname", "zweitname"],
                fr: ["deuxième prénom", "second prénom"],
                es: ["segundo nombre"],
                it: ["secondo nome"],
                nl: ["tweede voornaam", "tussenvoegsel"],
                pt: ["nome do meio"],
                tr: ["ikinci ad", "göbek adı"],
                xx: ["mname", "middlename"]),
            [PersonalInfoKeys.FamilyName] = Langs(
                en: ["last name", "family name", "surname", "last"],
                de: ["nachname", "familienname", "zuname"],
                fr: ["nom", "nom de famille", "nom de naissance"],
                es: ["apellido", "apellidos", "primer apellido"],
                it: ["cognome"],
                nl: ["achternaam", "familienaam"],
                pt: ["sobrenome", "apelido", "último nome"],
                tr: ["soyad", "soyadı", "soyadınız"],
                xx: ["lname", "lastname", "familyname"]),
            [PersonalInfoKeys.FullName] = Langs(
                en: ["name", "full name", "your name", "applicant name", "print name"],
                de: ["name", "vollständiger name", "vor und nachname"],
                fr: ["nom complet", "nom et prénom", "prénom et nom"],
                es: ["nombre completo", "nombre y apellidos"],
                it: ["nome completo", "nome e cognome"],
                nl: ["naam", "volledige naam"],
                pt: ["nome completo"],
                tr: ["ad soyad", "adı soyadı", "tam ad", "isim soyisim"],
                xx: ["fullname"]),
            [PersonalInfoKeys.Email] = Langs(
                en: ["email", "e-mail", "email address", "e-mail address", "mail"],
                de: ["e-mail-adresse", "email adresse"],
                fr: ["courriel", "adresse électronique", "adresse e-mail", "mél"],
                es: ["correo electrónico", "correo", "email"],
                it: ["posta elettronica", "indirizzo email", "indirizzo e-mail"],
                nl: ["e-mailadres", "emailadres"],
                pt: ["correio eletrónico", "correio eletrônico", "endereço de email"],
                tr: ["e-posta", "eposta", "e-posta adresi"],
                xx: ["emailaddress"]),
            [PersonalInfoKeys.Phone] = Langs(
                en: ["phone", "telephone", "phone number", "mobile", "cell", "cell phone", "tel", "daytime phone"],
                de: ["telefon", "telefonnummer", "handy", "mobil", "mobilnummer", "rufnummer"],
                fr: ["téléphone", "tél", "portable", "numéro de téléphone"],
                es: ["teléfono", "móvil", "celular", "número de teléfono"],
                it: ["telefono", "cellulare", "numero di telefono"],
                nl: ["telefoon", "telefoonnummer", "mobiel", "gsm"],
                pt: ["telefone", "telemóvel", "celular"],
                tr: ["telefon", "telefon numarası", "cep telefonu", "gsm"],
                xx: ["phonenumber", "telno", "tel no"]),
            [PersonalInfoKeys.AddressLine1] = Langs(
                en: ["address", "street", "street address", "address line 1", "home address", "mailing address"],
                de: ["straße", "strasse", "str", "anschrift", "adresse", "straße und hausnummer", "wohnanschrift"],
                fr: ["adresse", "rue", "adresse postale", "voie"],
                es: ["dirección", "domicilio", "calle"],
                it: ["indirizzo", "via", "residenza"],
                nl: ["adres", "straat", "straatnaam"],
                pt: ["endereço", "morada", "rua"],
                tr: ["adres", "sokak", "cadde"],
                xx: ["address1", "addr1", "streetaddress"]),
            [PersonalInfoKeys.AddressLine2] = Langs(
                en: ["address line 2", "apartment", "apt", "suite", "unit", "c o"],
                de: ["adresszusatz", "zusatz"],
                fr: ["complément d'adresse", "appartement"],
                es: ["piso", "apartamento", "dirección 2"],
                it: ["interno", "scala"],
                nl: ["toevoeging", "adresregel 2"],
                pt: ["complemento", "apartamento"],
                tr: ["daire", "adres 2"],
                xx: ["address2", "addr2"]),
            [PersonalInfoKeys.City] = Langs(
                en: ["city", "town", "city town"],
                de: ["ort", "wohnort", "stadt"],
                fr: ["ville", "localité", "commune"],
                es: ["ciudad", "localidad", "población", "municipio"],
                it: ["città", "comune", "località"],
                nl: ["plaats", "woonplaats", "stad"],
                pt: ["cidade", "localidade", "município"],
                tr: ["şehir", "ilçe"],
                xx: []),
            [PersonalInfoKeys.Region] = Langs(
                en: ["state", "province", "region", "county", "state province"],
                de: ["bundesland", "kanton", "region"],
                fr: ["région", "département", "province"],
                es: ["provincia", "región", "comunidad autónoma", "estado"],
                it: ["provincia", "regione"],
                nl: ["provincie", "regio"],
                pt: ["estado", "distrito", "região", "província"],
                tr: ["bölge", "eyalet"],
                xx: []),
            [PersonalInfoKeys.PostalCode] = Langs(
                en: ["zip", "zip code", "postal code", "postcode", "post code"],
                de: ["plz", "postleitzahl"],
                fr: ["code postal", "cp"],
                es: ["código postal"],
                it: ["cap", "codice postale"],
                nl: ["postcode"],
                pt: ["cep", "código postal"],
                tr: ["posta kodu"],
                xx: ["zipcode", "postalcode"]),
            [PersonalInfoKeys.Country] = Langs(
                en: ["country", "nation"],
                de: ["land", "staat"],
                fr: ["pays"],
                es: ["país"],
                it: ["paese", "nazione", "stato"],
                nl: ["land"],
                pt: ["país"],
                tr: ["ülke"],
                xx: []),
            [PersonalInfoKeys.DateOfBirth] = Langs(
                en: ["date of birth", "birth date", "birthdate", "birthday", "dob", "d o b"],
                de: ["geburtsdatum", "geburtstag", "geboren am"],
                fr: ["date de naissance", "né le", "née le"],
                es: ["fecha de nacimiento"],
                it: ["data di nascita"],
                nl: ["geboortedatum"],
                pt: ["data de nascimento"],
                tr: ["doğum tarihi"],
                xx: ["dateofbirth"]),
            [PersonalInfoKeys.Company] = Langs(
                en: ["company", "organization", "organisation", "employer", "company name", "business name"],
                de: ["firma", "unternehmen", "arbeitgeber", "firmenname"],
                fr: ["société", "entreprise", "employeur", "raison sociale"],
                es: ["empresa", "compañía", "organización"],
                it: ["azienda", "società", "ditta"],
                nl: ["bedrijf", "bedrijfsnaam", "organisatie", "werkgever"],
                pt: ["empresa", "organização"],
                tr: ["şirket", "firma", "kurum"],
                xx: []),
        };

    /// <summary>
    /// Gets the qualifier words (all eight languages, folded like <see cref="AutoFillMatcher.Tokenize"/>) that make a label
    /// about <i>someone or something else</i>: "Emergency contact name", "Father's name", "Spouse's date of birth",
    /// "Doctor's phone", "Previous address", "Name des Arbeitgebers". When such a word lies outside the matched phrase the
    /// match is capped below <see cref="AutoFillMatcher.DefaultThreshold"/>, so one-click AutoFill never puts the user's own
    /// data there (the word may still be part of a phrase, e.g. "employer" for <see cref="PersonalInfoKeys.Company"/>).
    /// </summary>
    public static IReadOnlySet<string> Qualifiers { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        // en
        "emergency", "father", "mother", "parent", "parents", "guardian", "spouse", "partner", "husband", "wife", "child",
        "children", "son", "daughter", "sibling", "brother", "sister", "relative", "kin", "witness", "doctor", "physician",
        "dentist", "gp", "employer", "reference", "referee", "beneficiary", "recipient", "previous", "former", "prior",
        "landlord", "agent", "representative", "maiden", "coapplicant", "cosigner", "guarantor",
        // de
        "notfall", "notfallkontakt", "vater", "mutter", "eltern", "erziehungsberechtigte", "erziehungsberechtigter", "vormund",
        "ehepartner", "ehegatte", "ehegattin", "ehemann", "ehefrau", "lebenspartner", "kind", "kinder", "sohn", "tochter",
        "geschwister", "bruder", "schwester", "angehorige", "angehoriger", "zeuge", "zeugin", "arzt", "arztin", "hausarzt",
        "arbeitgeber", "arbeitgebers", "referenz", "begunstigter", "begunstigte", "empfanger", "fruhere", "fruherer",
        "vorherige", "vorheriger", "bisherige", "bisheriger", "vermieter", "burge", "geburtsname", "ehepartners", "kindes",
        "vaters", "arztes", "zeugen", "angehorigen",
        // fr
        "urgence", "pere", "mere", "tuteur", "tutrice", "conjoint", "conjointe", "epoux", "epouse", "enfant", "enfants",
        "fils", "fille", "frere", "soeur", "temoin", "medecin", "docteur", "employeur", "beneficiaire", "destinataire",
        "precedent", "precedente", "ancien", "ancienne", "proprietaire", "garant",
        // es
        "emergencia", "padre", "madre", "padres", "tutora", "conyuge", "esposo", "esposa", "pareja", "hijo", "hija", "hijos",
        "hermano", "hermana", "familiar", "testigo", "medico", "empleador", "referencia", "beneficiario", "destinatario",
        "anterior", "arrendador", "avalista",
        // it
        "emergenza", "genitore", "genitori", "tutore", "coniuge", "marito", "moglie", "figlio", "figlia", "figli", "fratello",
        "sorella", "testimone", "dottore", "datore", "referenza", "precedente", "garante",
        // nl
        "nood", "noodgeval", "noodcontact", "vader", "moeder", "ouder", "ouders", "voogd", "echtgenoot", "echtgenote",
        "kinderen", "zoon", "dochter", "broer", "zus", "getuige", "arts", "huisarts", "dokter", "werkgever", "referentie",
        "begunstigde", "ontvanger", "vorige", "vorig", "voormalig", "voormalige", "verhuurder",
        // pt
        "pai", "mae", "pais", "conjuge", "marido", "filho", "filha", "filhos", "irmao", "irma", "testemunha", "empregador",
        "fiador",
        // tr
        "acil", "baba", "anne", "veli", "vasi", "cocuk", "ogul", "kiz", "kız", "kardes", "tanik", "tanık", "doktor", "hekim",
        "isveren", "referans", "alici", "alıcı", "lehtar", "onceki", "eski", "kefil",
    };

    private static IReadOnlyDictionary<string, IReadOnlyList<string>> Langs(
        string[] en, string[] de, string[] fr, string[] es, string[] it, string[] nl, string[] pt, string[] tr, string[] xx)
        => new Dictionary<string, IReadOnlyList<string>>
        {
            ["en"] = en, ["de"] = de, ["fr"] = fr, ["es"] = es, ["it"] = it, ["nl"] = nl, ["pt"] = pt, ["tr"] = tr, ["xx"] = xx,
        };
}
